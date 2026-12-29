using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using VmPortal.Core;

namespace VmPortal.Proxmox;

/// <summary>Error reported by Proxmox. The raw message can contain host names; always pass it through HostNameFilter before showing it.</summary>
public sealed class ProxmoxException(int status, string message) : Exception(message) { public int Status { get; } = status; }

public sealed record ApiResult(JsonNode? Data, string Host);

/// <summary>
/// Talks to the cluster with the service account. A login ticket is used instead of an API token, because Proxmox
/// does not support API tokens for the console endpoints.
/// </summary>
public sealed class ProxmoxClient : IDisposable
{
    readonly ProxmoxOptions _o;
    readonly ILogger<ProxmoxClient> _log;
    readonly HttpMessageInvoker _http;
    readonly SemaphoreSlim _loginGate = new(1, 1);
    sealed record Ticket(string Value, string Csrf, DateTime At);
    volatile Ticket? _ticket;
    volatile int _preferred;

    public ProxmoxClient(ProxmoxOptions o, ILogger<ProxmoxClient> log)
    {
        (_o, _log) = (o, log);
        var ssl = new SslClientAuthenticationOptions();
        if (o.CaCertificatePath.Length > 0)
        {
            // Trust only the cluster CA, not the public roots. Host name validation stays on.
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            policy.CustomTrustStore.ImportFromPemFile(o.CaCertificatePath);
            if (policy.CustomTrustStore.Count == 0) throw new InvalidOperationException("Geen certificaat gevonden in " + o.CaCertificatePath);
            ssl.CertificateChainPolicy = policy;
        }
        _http = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = ssl,
        });
    }

    static string Base(string host) => "https://" + (host.Contains(':') ? host : host + ":8006");

    public async Task<JsonNode?> GetAsync(string path, CancellationToken ct) => (await SendAsync(HttpMethod.Get, path, null, ct)).Data;
    public async Task<JsonNode?> PostAsync(string path, Dictionary<string, string> form, CancellationToken ct) => (await SendAsync(HttpMethod.Post, path, form, ct)).Data;
    public async Task<JsonNode?> PutAsync(string path, Dictionary<string, string> form, CancellationToken ct) => (await SendAsync(HttpMethod.Put, path, form, ct)).Data;
    public async Task<JsonNode?> DeleteAsync(string path, CancellationToken ct) => (await SendAsync(HttpMethod.Delete, path, null, ct)).Data;

    public async Task<ApiResult> SendAsync(HttpMethod method, string path, Dictionary<string, string>? form, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var ticket = await TicketAsync(ct);
            try { return await SendOnceAsync(method, path, form, ticket, ct); }
            catch (ProxmoxException ex) when (ex.Status == 401 && attempt == 0)
            {
                // 401 means the call was not executed, so one retry with a fresh ticket is safe.
                await _loginGate.WaitAsync(ct);
                try { if (_ticket == ticket) _ticket = null; } finally { _loginGate.Release(); }
            }
        }
    }

    async Task<Ticket> TicketAsync(CancellationToken ct)
    {
        if (_ticket is { } t && t.At > DateTime.UtcNow.AddMinutes(-60)) return t; // valid for two hours
        await _loginGate.WaitAsync(ct);
        try
        {
            if (_ticket is { } again && again.At > DateTime.UtcNow.AddMinutes(-60)) return again;
            var r = await SendOnceAsync(HttpMethod.Post, "access/ticket", new() { ["username"] = _o.Username, ["password"] = _o.Password }, null, ct);
            var (value, csrf) = (r.Data.Str("ticket"), r.Data.Str("CSRFPreventionToken"));
            if (value is null || csrf is null) throw new ProxmoxException(401, "Het serviceaccount kan niet inloggen (staat er 2FA op?)");
            return _ticket = new Ticket(value, csrf, DateTime.UtcNow);
        }
        finally { _loginGate.Release(); }
    }

    async Task<ApiResult> SendOnceAsync(HttpMethod method, string path, Dictionary<string, string>? form, Ticket? ticket, CancellationToken ct)
    {
        var start = _preferred;
        Exception? last = null;
        var unsure = false;
        for (var i = 0; i < _o.Hosts.Length; i++)
        {
            var index = (start + i) % _o.Hosts.Length;
            var host = _o.Hosts[index];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                using var req = new HttpRequestMessage(method, $"{Base(host)}/api2/json/{path}");
                if (ticket is not null)
                {
                    req.Headers.TryAddWithoutValidation("Cookie", "PVEAuthCookie=" + Uri.EscapeDataString(ticket.Value));
                    if (method != HttpMethod.Get) req.Headers.TryAddWithoutValidation("CSRFPreventionToken", ticket.Csrf);
                }
                if (form is not null) req.Content = new FormUrlEncodedContent(form);
                using var res = await _http.SendAsync(req, timeout.Token);
                var body = await res.Content.ReadAsStringAsync(timeout.Token);
                _preferred = index;
                if (res.IsSuccessStatusCode) return new(Parse(body)?["data"], host);
                throw new ProxmoxException((int)res.StatusCode, ErrorText(res, body));
            }
            catch (HttpRequestException ex) when (method == HttpMethod.Get || ex.HttpRequestError is
                HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError)
            {
                // The connection was never made, so nothing was executed: safe to try the next host.
                _log.LogWarning("Proxmox-host {Host} niet bereikbaar: {Error}", host, ex.InnerException?.Message ?? ex.Message);
                last = ex;
            }
            catch (HttpRequestException ex) { last = ex; unsure = true; break; }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
                if (method != HttpMethod.Get) { unsure = true; break; } // may have been executed; never repeat a change
            }
        }
        _log.LogError(last, "Proxmox-aanroep {Method} {Path} mislukt", method, path);
        // 503: certainly not executed. 504: a change may have been executed.
        throw unsure && path != "access/ticket"
            ? new PortalException(504, "Geen antwoord van het virtualisatieplatform. Controleer de status van de VM voordat je het opnieuw probeert.")
            : new PortalException(503, "Het virtualisatieplatform is nu niet bereikbaar.");
    }

    static JsonNode? Parse(string body) { try { return JsonNode.Parse(body); } catch (JsonException) { return null; } }

    static string ErrorText(HttpResponseMessage res, string body)
    {
        var json = Parse(body);
        var parts = new List<string> { json.Str("message")?.Trim() ?? res.ReasonPhrase ?? $"HTTP {(int)res.StatusCode}" };
        if (json?["errors"] is JsonObject errors) parts.AddRange(errors.Select(e => $"{e.Key}: {e.Value?.ToString().Trim()}"));
        return string.Join(" ", parts);
    }

    /// <summary>The VNC port only exists on the host that answered vncproxy, so the websocket must go to that same host.</summary>
    public async Task<ClientWebSocket> ConnectConsoleAsync(string host, string node, int vmid, string port, string vncTicket, CancellationToken ct)
    {
        var ticket = await TicketAsync(ct);
        var ws = new ClientWebSocket();
        try
        {
            ws.Options.AddSubProtocol("binary");
            ws.Options.SetRequestHeader("Cookie", "PVEAuthCookie=" + Uri.EscapeDataString(ticket.Value));
            ws.Options.KeepAliveInterval = TimeSpan.Zero;
            var url = $"{Base(host).Replace("https://", "wss://")}/api2/json/nodes/{node}/qemu/{vmid}/vncwebsocket?port={port}&vncticket={Uri.EscapeDataString(vncTicket)}";
            await ws.ConnectAsync(new Uri(url), _http, ct);
            return ws;
        }
        catch { ws.Dispose(); throw; }
    }

    public void Dispose() => _http.Dispose();
}

public static class JsonHelpers
{
    /// <summary>Proxmox returns numbers sometimes as string and sometimes as number.</summary>
    public static string? Str(this JsonNode? n, string key) => (n as JsonObject)?[key] is JsonValue v ? v.ToString() : null;
    public static long Num(this JsonNode? n, string key) => (long)n.Dbl(key);
    public static double Dbl(this JsonNode? n, string key) =>
        double.TryParse(n.Str(key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
    public static IEnumerable<JsonNode> Items(this JsonNode? n) => (n as JsonArray)?.OfType<JsonNode>() ?? [];
}
