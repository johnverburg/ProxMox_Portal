namespace VmPortal.Core;

public sealed class PortalOptions
{
    /// <summary>Exact external URL, e.g. https://vmportal.example.nl</summary>
    public string PublicUrl { get; set; } = "";
    public int SessionHours { get; set; } = 8;
    /// <summary>A new group member may be missing from Graph for a moment; do not end sessions younger than this.</summary>
    public int GroupCheckGraceMinutes { get; set; } = 10;
    public string Origin => new Uri(PublicUrl).GetLeftPart(UriPartial.Authority);
}

public sealed class EntraOptions
{
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    /// <summary>Preferred: certificate in LocalMachine\My. Leave empty to use the ClientSecret secret.</summary>
    public string CertificateThumbprint { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    /// <summary>Optional: object IDs of the two groups, to list members before their first login.</summary>
    public string UserGroupId { get; set; } = "";
    public string AdminGroupId { get; set; } = "";
    public string Authority { get; set; } = "https://login.microsoftonline.com";
    public string GraphUrl { get; set; } = "https://graph.microsoft.com";
    public bool ReadsGroups => UserGroupId.Length > 0 || AdminGroupId.Length > 0;
}

public sealed class ProxmoxOptions
{
    /// <summary>All cluster hosts; the portal fails over between them.</summary>
    public string[] Hosts { get; set; } = [];
    public string Username { get; set; } = "svc-portal@pve";
    public string Password { get; set; } = "";
    /// <summary>Copy of /etc/pve/pve-root-ca.pem. Empty = use the Windows trust store.</summary>
    public string CaCertificatePath { get; set; } = "";
}

public static class Roles
{
    public const string User = "Portal.User";
    public const string Admin = "Portal.Admin";
}

/// <summary>An error whose message is safe to show to the user.</summary>
public sealed class PortalException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    public static PortalException NotFound() => new(404, "Deze VM bestaat niet.");
    public static PortalException Bad(string message) => new(400, message);
}
