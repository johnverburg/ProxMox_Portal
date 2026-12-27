using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VmPortal.Core;

public sealed class UpdateOptions
{
    public string ApiUrl { get; set; } = "https://api.github.com/repos/johnverburg/ProxMox_Portal/releases/latest";
}

public sealed record UpdateStatus(string State, string? Step, string? Message, string? From, string? To, string? By, bool RunInstaller, DateTimeOffset? Time);
public sealed record UpdateInfo(string Current, string? Latest, bool Available, string? Notes, string? Url, string? Error, bool CanInstall, bool Waiting, UpdateStatus? Status);

/// <summary>
/// Looks for a newer release and leaves a request for the update helper (scripts/update.ps1). The portal cannot replace its
/// own files: the helper runs separately, downloads the release itself and decides itself whether it can be trusted.
/// </summary>
public sealed class UpdateService(UpdateOptions options, IHttpClientFactory http, AuditLog audit, ILogger<UpdateService> log)
{
    public static readonly string Current = Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
    static readonly string Dir = Environment.GetEnvironmentVariable("VMPORTAL_UPDATE")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "VmPortalUpdate");
    static string RequestFile => Path.Combine(Dir, "request", "request.json");

    readonly SemaphoreSlim _gate = new(1, 1);
    (DateTime Until, string? Latest, string? Notes, string? Url, string? Error) _cache;

    public async Task<UpdateInfo> GetAsync(bool refresh, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { if (refresh || _cache.Until < DateTime.UtcNow) _cache = await CheckAsync(ct); }
        finally { _gate.Release(); }
        var newer = Version.TryParse(_cache.Latest, out var latest) && latest > Version.Parse(Current);
        return new(Current, _cache.Latest, newer, _cache.Notes, _cache.Url, _cache.Error, File.Exists(Path.Combine(Dir, "config.json")), File.Exists(RequestFile), ReadStatus());
    }

    async Task<(DateTime, string?, string?, string?, string?)> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, options.ApiUrl);
            req.Headers.UserAgent.ParseAdd("VM-portal");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await http.CreateClient("updates").SendAsync(req, ct);
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return (DateTime.UtcNow.AddHours(1), null, null, null, "Er is nog geen release op GitHub gevonden.");
            res.EnsureSuccessStatusCode();
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
            var tag = json?["tag_name"]?.GetValue<string>() ?? "";
            if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var v) || v.Build < 0 || v.Revision >= 0) throw new InvalidDataException("tag_name: " + tag);
            var notes = json?["body"]?.GetValue<string>() ?? "";
            var url = json?["html_url"]?.GetValue<string>();
            return (DateTime.UtcNow.AddHours(6), v.ToString(3), notes.Length > 6000 ? notes[..6000] + "…" : notes, url?.StartsWith("https://", StringComparison.Ordinal) == true ? url : null, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException or InvalidOperationException)
        {
            log.LogWarning("Controleren op updates mislukt: {Error}", ex.Message);
            return (DateTime.UtcNow.AddMinutes(10), null, null, null, "GitHub is niet bereikbaar vanaf de portalserver.");
        }
    }

    UpdateStatus? ReadStatus()
    {
        var path = Path.Combine(Dir, "status.json");
        try { return File.Exists(path) ? JsonSerializer.Deserialize<UpdateStatus>(File.ReadAllText(path), JsonDefaults.Line) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; } // being replaced right now
    }

    public async Task StartAsync(PortalUser user, string? version, CancellationToken ct)
    {
        var info = await GetAsync(true, ct);
        if (!info.CanInstall) throw new PortalException(409, "De updatehulp is niet geïnstalleerd. Voer het installatiescript opnieuw uit op de server.");
        if (!info.Available || info.Latest != version) throw new PortalException(409, "Deze versie is niet (meer) de nieuwste. Controleer opnieuw op updates.");
        if (info.Status is { State: "running", Time: { } t } && t > DateTimeOffset.UtcNow.AddMinutes(-30)) throw new PortalException(409, "Er loopt al een update.");
        try
        {
            using var fs = new FileStream(RequestFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(fs, new { version, by = user.Upn }, JsonDefaults.Line, ct);
        }
        catch (IOException) when (File.Exists(RequestFile)) { throw new PortalException(409, "Er loopt al een update."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogError(ex, "Updateverzoek kon niet worden geschreven");
            throw new PortalException(500, "De portal kan het updateverzoek niet klaarzetten. Voer het installatiescript opnieuw uit op de server.");
        }
        audit.Write(user, "Portal bijwerken", null, $"{Current} → {version}", "gestart");
    }

    /// <summary>At startup: writes the version change to the log, whoever or whatever caused it.</summary>
    public void RecordVersion()
    {
        var path = Path.Combine(Secrets.DataPath, "version.txt");
        var before = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        if (before == Current) return;
        File.WriteAllText(path, Current);
        if (before is not null) audit.Write(new PortalUser("", "VM portal", "", true), "Portal bijgewerkt", null, $"{before} → {Current}", "gelukt");
    }
}
