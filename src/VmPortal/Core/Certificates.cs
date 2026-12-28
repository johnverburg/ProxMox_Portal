using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using VmPortal.Proxmox;

namespace VmPortal.Core;

/// <summary>Kind: website, entra, hosts or ca. State: ok, soon, expired or error. Hosts are numbered, never named.</summary>
public sealed record CertificateInfo(string Kind, string State, DateTimeOffset? NotAfter, int? DaysLeft, string? Subject, string? Issuer, string? Thumbprint, int[] Hosts, string? Error);
public sealed record CertificateOverview(DateTimeOffset CheckedAt, bool UsesClientSecret, IReadOnlyList<CertificateInfo> Items);

/// <summary>
/// Shows the certificates that are really in use right now. The website and the hosts are asked over TLS, so a renewed
/// certificate is noticed without a restart or a setting.
/// </summary>
public sealed class CertificateService(PortalOptions portal, EntraOptions entra, ProxmoxOptions proxmox, HostNameFilter filter, ILogger<CertificateService> log)
{
    public static readonly TimeSpan WarnBefore = TimeSpan.FromDays(14);
    readonly SemaphoreSlim _gate = new(1, 1);
    CertificateOverview? _cache;
    DateTimeOffset _started;

    public async Task<CertificateOverview> GetAsync(bool refresh, CancellationToken ct)
    {
        var asked = DateTimeOffset.UtcNow;
        await _gate.WaitAsync(ct);
        try
        {
            // A refresh always looks again; only a check that began while waiting for another one is recent enough.
            if (_cache is not null && _started > (refresh ? asked : asked - TimeSpan.FromMinutes(5))) return _cache;
            var started = DateTimeOffset.UtcNow;
            _cache = await CheckAsync(ct);
            _started = started;
            return _cache;
        }
        finally { _gate.Release(); }
    }

    async Task<CertificateOverview> CheckAsync(CancellationToken ct)
    {
        var url = new Uri(portal.PublicUrl);
        // Straight to this server, with the public name: that is what IIS chooses the certificate by.
        var website = WebsiteAsync(url, ct);
        var hosts = proxmox.Hosts.Select(h =>
        {
            var p = h.Split(':');
            return ServedAsync(p[0], p.Length > 1 ? int.Parse(p[1]) : 8006, p[0], ct);
        }).ToArray();
        await Task.WhenAll([website, .. hosts]);

        var items = new List<CertificateInfo> { Describe("website", website.Result, "Niet bereikbaar.") };
        if (entra.CertificateThumbprint.Length > 0) items.Add(Describe("entra", FromStore(entra.CertificateThumbprint), "Niet gevonden op de portalserver."));
        items.AddRange(hosts.Select((h, i) => (Cert: h.Result, Number: i + 1)).GroupBy(h => h.Cert?.Thumbprint)
            .Select(g => Describe("hosts", g.First().Cert, "Niet bereikbaar.", [.. g.Select(h => h.Number)])));
        if (proxmox.CaCertificatePath.Length > 0) items.Add(Describe("ca", FromFile(proxmox.CaCertificatePath), "Niet gevonden op de portalserver."));
        return new(DateTimeOffset.UtcNow, entra.CertificateThumbprint.Length == 0, items);
    }

    async Task<X509Certificate2?> WebsiteAsync(Uri url, CancellationToken ct) =>
        await ServedAsync(IPAddress.Loopback.ToString(), url.Port, url.Host, ct)
        ?? await ServedAsync(url.Host, url.Port, url.Host, ct); // IIS bound to one address does not answer on loopback

    CertificateInfo Describe(string kind, X509Certificate2? cert, string missing, int[]? hosts = null)
    {
        hosts ??= [];
        if (cert is null) return new(kind, "error", null, null, null, null, null, hosts, missing);
        using (cert)
        {
            DateTimeOffset until = cert.NotAfter.ToUniversalTime(), now = DateTimeOffset.UtcNow;
            var state = until <= now ? "expired" : until - now <= WarnBefore ? "soon" : "ok";
            string Name(bool issuer) => cert.GetNameInfo(X509NameType.SimpleName, issuer);
            // The standard certificate of a host carries its name.
            var subject = kind == "hosts" ? filter.Clean(Name(false)) : Name(false);
            return new(kind, state, until, (int)Math.Floor((until - now).TotalDays), subject, Name(true), cert.Thumbprint, hosts, null);
        }
    }

    /// <summary>Only looks at the certificate and sends nothing, so an expired or unknown one must not stop it.</summary>
    async Task<X509Certificate2?> ServedAsync(string address, int port, string name, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(address, port, timeout.Token);
            await using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = name,
                AllowTlsResume = false, // a resumed session could still show the previous certificate
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            }, timeout.Token);
            return ssl.RemoteCertificate is { } c ? X509CertificateLoader.LoadCertificate(c.GetRawCertData()) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is SocketException or IOException or AuthenticationException or OperationCanceledException)
        {
            log.LogInformation("Certificaat van {Address}:{Port} niet gelezen: {Error}", address, port, ex.Message);
            return null;
        }
    }

    static X509Certificate2? FromStore(string thumbprint)
    {
        using var store = new X509Store(StoreName.My, OperatingSystem.IsWindows() ? StoreLocation.LocalMachine : StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, new string(thumbprint.Where(char.IsAsciiHexDigit).ToArray()), validOnly: false).FirstOrDefault();
    }

    static X509Certificate2? FromFile(string path)
    {
        try { return X509Certificate2.CreateFromPem(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return null; }
    }
}
