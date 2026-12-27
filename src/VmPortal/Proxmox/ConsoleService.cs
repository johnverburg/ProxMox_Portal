using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using VmPortal.Core;

namespace VmPortal.Proxmox;

/// <summary>
/// Relays the VM screen. The browser gets a one-time portal ticket; the Proxmox ticket, host name and port stay on the server.
/// </summary>
public sealed class ConsoleService(ProxmoxClient pve, VmService vms, AuditLog audit, MembershipCheck membership, IHostApplicationLifetime life, ILogger<ConsoleService> log)
{
    sealed record Pending(string Oid, VmRecord Vm, string Host, string Port, string Ticket, DateTime Expires);
    readonly ConcurrentDictionary<string, Pending> _pending = new();

    public async Task<object> PrepareAsync(PortalUser user, VmRecord vm, CancellationToken ct)
    {
        if (vm.Status != "running") throw new PortalException(409, "De console werkt alleen als de VM aanstaat.");
        foreach (var p in _pending.Where(p => p.Value.Expires < DateTime.UtcNow)) _pending.TryRemove(p.Key, out _);
        var r = await pve.SendAsync(HttpMethod.Post, $"{vm.Path}/vncproxy", new() { ["websocket"] = "1" }, ct);
        var (port, ticket) = (r.Data.Str("port"), r.Data.Str("ticket"));
        if (port is null || ticket is null) throw new PortalException(502, "De console kon niet worden geopend.");
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _pending[id] = new(user.Oid, vm, r.Host, port, ticket, DateTime.UtcNow.AddSeconds(9)); // Proxmox itself closes the port after 10 s
        // This password only works inside the VNC session behind our own websocket.
        return new { id, password = r.Data.Str("password") ?? ticket };
    }

    public async Task RelayAsync(HttpContext ctx, PortalUser user, string id, AuthenticationProperties? session)
    {
        if (!_pending.TryRemove(id, out var p) || p.Oid != user.Oid || p.Expires < DateTime.UtcNow) { ctx.Response.StatusCode = 404; return; }
        await vms.RequireAsync(user, p.Vm.Vmid, ctx.RequestAborted);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, life.ApplicationStopping);
        ClientWebSocket upstream;
        try { upstream = await pve.ConnectConsoleAsync(p.Host, p.Vm.Node, p.Vm.Vmid, p.Port, p.Ticket, cts.Token); }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException)
        {
            log.LogWarning(ex, "Console van VM {Vmid} kon niet worden geopend", p.Vm.Vmid);
            ctx.Response.StatusCode = 502;
            return;
        }
        using var _ = upstream;
        using var browser = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        { SubProtocol = ctx.WebSockets.WebSocketRequestedProtocols.Contains("binary") ? "binary" : null, KeepAliveInterval = TimeSpan.FromSeconds(30) });
        audit.Write(user, "Console openen", p.Vm.Ref, null, "geopend");
        var reason = "Verbinding gesloten";
        try
        {
            var guard = GuardAsync(user, p.Vm, session, cts.Token);
            var first = await Task.WhenAny(PumpAsync(browser, upstream, cts.Token), PumpAsync(upstream, browser, cts.Token), guard);
            if (first == guard && guard.IsCompletedSuccessfully) reason = "Geen toegang meer";
        }
        finally
        {
            if (reason != "Verbinding gesloten" && browser.State == WebSocketState.Open)
                try { await browser.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, reason, CancellationToken.None); } catch (WebSocketException) { }
            await cts.CancelAsync();
            browser.Abort(); upstream.Abort();
            audit.Write(user, "Console sluiten", p.Vm.Ref, null, reason.ToLowerInvariant());
        }
    }

    /// <summary>Ends an open console when the right on the VM is withdrawn or the login session ends.</summary>
    async Task GuardAsync(PortalUser user, VmRecord vm, AuthenticationProperties? session, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            if (session?.ExpiresUtc < DateTimeOffset.UtcNow || !await membership.StillAllowedAsync(user, session?.IssuedUtc, ct)) return;
            try { if ((await vms.RequireAsync(user, vm.Vmid, ct)).Uid != vm.Uid && vm.Uid is not null) return; }
            catch (PortalException ex) when (ex.Status == 404) { return; }
            catch (Exception ex) when (ex is PortalException or ProxmoxException) { } // platform hiccup: keep the screen open
        }
    }

    static async Task PumpAsync(WebSocket from, WebSocket to, CancellationToken ct)
    {
        // Proxmox refuses fragmented frames and frames above 128 KB, so every forwarded frame is complete on its own.
        // RFB is a byte stream: splitting a message into several complete frames is harmless.
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var r = await from.ReceiveAsync(buffer.AsMemory(), ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                if (r.Count > 0) await to.SendAsync(buffer.AsMemory(0, r.Count), WebSocketMessageType.Binary, true, ct);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
    }
}
