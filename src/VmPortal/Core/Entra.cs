using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace VmPortal.Core;

/// <summary>Proves the portal's own identity to Entra ID, with a certificate (preferred) or a client secret.</summary>
public sealed class EntraCredential(EntraOptions o)
{
    readonly Lazy<X509Certificate2?> _cert = new(() => FindCertificate(o.CertificateThumbprint));
    public bool UsesCertificate => o.CertificateThumbprint.Length > 0;
    public string TokenEndpoint => $"{o.Authority}/{o.TenantId}/oauth2/v2.0/token";
    public const string AssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";

    static X509Certificate2? FindCertificate(string thumbprint)
    {
        if (thumbprint.Length == 0) return null;
        using var store = new X509Store(StoreName.My, OperatingSystem.IsWindows() ? StoreLocation.LocalMachine : StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        var clean = new string(thumbprint.Where(char.IsAsciiHexDigit).ToArray());
        return store.Certificates.Find(X509FindType.FindByThumbprint, clean, validOnly: false).FirstOrDefault(c => c.HasPrivateKey)
            ?? throw new InvalidOperationException($"Certificaat {clean} met private key niet gevonden in LocalMachine\\My, of de app pool mag de private key niet lezen.");
    }

    public string CreateAssertion() => new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
    {
        Issuer = o.ClientId,
        Audience = TokenEndpoint,
        Claims = new Dictionary<string, object> { ["sub"] = o.ClientId, ["jti"] = Guid.NewGuid().ToString() },
        NotBefore = DateTime.UtcNow.AddMinutes(-1),
        Expires = DateTime.UtcNow.AddMinutes(5),
        SigningCredentials = new X509SigningCredentials(_cert.Value!, SecurityAlgorithms.RsaSha256),
    });

    public void AddTo(IDictionary<string, string> form)
    {
        form["client_id"] = o.ClientId;
        if (UsesCertificate) { form["client_assertion_type"] = AssertionType; form["client_assertion"] = CreateAssertion(); }
        else form["client_secret"] = o.ClientSecret;
    }
}

public sealed record DirectoryMember(string Oid, string Name, string Upn, bool IsAdmin);

/// <summary>Optional: reads the members of the portal groups so admins can grant VMs before a first login.</summary>
public sealed class EntraDirectory(EntraOptions o, EntraCredential credential, IHttpClientFactory http, ILogger<EntraDirectory> log)
{
    readonly SemaphoreSlim _gate = new(1, 1);
    (DateTime At, IReadOnlyList<DirectoryMember>? Members) _cache;

    /// <summary>null = not configured or unreachable; the caller then falls back to users who logged in before.</summary>
    public async Task<IReadOnlyList<DirectoryMember>?> MembersAsync(bool refresh, CancellationToken ct)
    {
        if (!o.ReadsGroups) return null;
        await _gate.WaitAsync(ct);
        try
        {
            if (!refresh && _cache.At > DateTime.UtcNow.AddMinutes(-5)) return _cache.Members;
            try
            {
                var client = http.CreateClient("graph");
                var token = await TokenAsync(client, ct);
                var all = new Dictionary<string, DirectoryMember>();
                if (o.UserGroupId.Length > 0) await foreach (var m in GroupAsync(client, token, o.UserGroupId, false, ct)) all[m.Oid] = m;
                if (o.AdminGroupId.Length > 0) await foreach (var m in GroupAsync(client, token, o.AdminGroupId, true, ct)) all[m.Oid] = m;
                _cache = (DateTime.UtcNow, [.. all.Values]);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Entra-groepsleden konden niet worden gelezen");
                _cache = (DateTime.UtcNow.AddMinutes(-4), null); // retry after a minute
            }
            return _cache.Members;
        }
        finally { _gate.Release(); }
    }

    async Task<string> TokenAsync(HttpClient client, CancellationToken ct)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["scope"] = "https://graph.microsoft.com/.default" };
        credential.AddTo(form);
        using var r = await client.PostAsync(credential.TokenEndpoint, new FormUrlEncodedContent(form), ct);
        r.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
        return json?["access_token"]?.GetValue<string>() ?? throw new InvalidOperationException("Geen access_token ontvangen.");
    }

    async IAsyncEnumerable<DirectoryMember> GroupAsync(HttpClient client, string token, string group, bool admin,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // Direct members only: Entra does not assign app roles through nested groups either.
        string? url = $"{o.GraphUrl}/v1.0/groups/{Uri.EscapeDataString(group)}/members/microsoft.graph.user?$select=id,displayName,userPrincipalName&$count=true&$top=999";
        while (url is not null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.Add("ConsistencyLevel", "eventual"); // required by Graph for the /microsoft.graph.user cast
            using var r = await client.SendAsync(req, ct);
            r.EnsureSuccessStatusCode();
            var json = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));
            foreach (var u in json?["value"]?.AsArray() ?? [])
            {
                if (u?["id"]?.GetValue<string>() is not { } id) continue;
                yield return new(id, u["displayName"]?.GetValue<string>() ?? id, u["userPrincipalName"]?.GetValue<string>() ?? "", admin);
            }
            var next = json?["@odata.nextLink"]?.GetValue<string>();
            url = next is not null && next.StartsWith(o.GraphUrl + "/", StringComparison.OrdinalIgnoreCase) ? next : null;
        }
    }
}

/// <summary>
/// Ends running sessions of people who left the portal groups. Only possible when both groups can be read; otherwise,
/// or when Graph is unreachable, the role from the login stays valid until the session ends.
/// </summary>
public sealed class MembershipCheck(EntraOptions entra, PortalOptions portal, EntraDirectory directory)
{
    public async Task<bool> StillAllowedAsync(PortalUser user, DateTimeOffset? loggedIn, CancellationToken ct)
    {
        if (entra.UserGroupId.Length == 0 || entra.AdminGroupId.Length == 0) return true;
        if (loggedIn > DateTimeOffset.UtcNow.AddMinutes(-portal.GroupCheckGraceMinutes)) return true;
        if (await directory.MembersAsync(false, ct) is not { } members) return true;
        return members.FirstOrDefault(m => m.Oid == user.Oid) is { } m && (m.IsAdmin || !user.IsAdmin);
    }
}
