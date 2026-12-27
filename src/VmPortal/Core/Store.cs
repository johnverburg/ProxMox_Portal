using System.Text.Json;

namespace VmPortal.Core;

/// <summary>One ticked VM. Uid is the permanent guest identity of Proxmox VE 9.3; SmbiosId only bridges VMs that have no uid yet.</summary>
public sealed record Grant(int Vmid, string? Uid, string? SmbiosId, string VmName, string GrantedBy, DateTimeOffset GrantedAt);

public sealed class StoredUser
{
    public string Oid { get; set; } = "";
    public string Name { get; set; } = "";
    public string Upn { get; set; } = "";
    public DateTimeOffset? LastLogin { get; set; }
    public bool IsAdmin { get; set; }
    public int Version { get; set; }
    public List<Grant> Grants { get; set; } = [];
}

/// <summary>Limits per VM for portal users. null = unlimited. Admins are never limited.</summary>
public sealed record Limits(int? MaxCores = null, int? MaxMemoryMb = null, int? MaxDiskGb = null);

public sealed class StoreState
{
    public Dictionary<string, StoredUser> Users { get; set; } = [];
    public Limits Limits { get; set; } = new();
}

/// <summary>Small file-backed store: the state fits in memory and every change is written atomically with a .bak copy.</summary>
public sealed class Store
{
    readonly string _path = Path.Combine(Secrets.DataPath, "permissions.json");
    readonly Lock _lock = new();
    StoreState _state;

    public Store()
    {
        Directory.CreateDirectory(Secrets.DataPath);
        // A damaged file must stop the portal, not silently start without permissions.
        _state = File.Exists(_path)
            ? JsonSerializer.Deserialize<StoreState>(File.ReadAllText(_path), JsonDefaults.Indented) ?? throw new InvalidDataException(_path)
            : new StoreState();
    }

    public T Read<T>(Func<StoreState, T> read) { lock (_lock) return read(_state); }

    public T Update<T>(Func<StoreState, T> change)
    {
        lock (_lock)
        {
            // Work on a copy so that a failed change or write leaves the live state untouched.
            var copy = JsonSerializer.Deserialize<StoreState>(JsonSerializer.Serialize(_state, JsonDefaults.Indented), JsonDefaults.Indented)!;
            var result = change(copy);
            AtomicFile.Write(_path, JsonSerializer.Serialize(copy, JsonDefaults.Indented));
            _state = copy;
            return result;
        }
    }

    public Limits Limits => Read(s => s.Limits);
    public Grant[] GrantsOf(string oid) => Read(s => s.Users.TryGetValue(oid, out var u) ? u.Grants.ToArray() : []);

    public void RecordLogin(PortalUser user) => Update(s =>
    {
        if (!s.Users.TryGetValue(user.Oid, out var u)) s.Users[user.Oid] = u = new StoredUser { Oid = user.Oid };
        (u.Name, u.Upn, u.IsAdmin, u.LastLogin) = (user.Name, user.Upn, user.IsAdmin, DateTimeOffset.UtcNow);
        return true;
    });

    public void RemoveGrantsFor(int vmid) => Update(s => s.Users.Values.Sum(u =>
    {
        var n = u.Grants.RemoveAll(g => g.Vmid == vmid);
        if (n > 0) u.Version++;
        return n;
    }));
}

public sealed record AuditEntry(DateTimeOffset Time, string User, string Upn, string Action, int? Vmid, string? Vm, string? Detail, string Result);

/// <summary>Append-only log, one JSON object per line, one file per month.</summary>
public sealed class AuditLog(ILogger<AuditLog> log)
{
    readonly Lock _lock = new();
    readonly string _dir = Directory.CreateDirectory(Path.Combine(Secrets.DataPath, "audit")).FullName;

    public void Write(PortalUser user, string action, VmRecordRef? vm, string? detail, string result)
    {
        var e = new AuditEntry(DateTimeOffset.UtcNow, user.Name, user.Upn, action, vm?.Vmid, vm?.Name, detail, result);
        lock (_lock) File.AppendAllText(Path.Combine(_dir, $"{e.Time:yyyy-MM}.jsonl"), JsonSerializer.Serialize(e, JsonDefaults.Line) + "\n");
        log.LogInformation("AUDIT {Upn} {Action} vm={Vmid} {Detail} => {Result}", OneLine(e.Upn), action, e.Vmid, OneLine(detail), OneLine(result));
    }

    static string? OneLine(string? s) => s?.ReplaceLineEndings(" ");

    /// <summary>The log is stored in Dutch; "also" carries the stored terms that match a search in another language.</summary>
    public List<AuditEntry> Read(int take, string? search, string[] also)
    {
        var result = new List<AuditEntry>();
        string[] files;
        lock (_lock) files = Directory.GetFiles(_dir, "*.jsonl").OrderDescending().ToArray();
        foreach (var f in files)
        {
            string[] lines;
            lock (_lock) lines = File.ReadAllLines(f);
            for (var i = lines.Length - 1; i >= 0; i--)
            {
                AuditEntry? e;
                try { e = JsonSerializer.Deserialize<AuditEntry>(lines[i], JsonDefaults.Line); } catch (JsonException) { continue; }
                if (e is null) continue;
                if (!string.IsNullOrWhiteSpace(search) &&
                    !$"{e.User} {e.Upn} {e.Action} {e.Vmid} {e.Vm} {e.Detail} {e.Result}".Contains(search, StringComparison.OrdinalIgnoreCase)
                    && !also.Any(a => e.Action == a || e.Result == a || e.Result.StartsWith(a + ":", StringComparison.Ordinal))) continue;
                result.Add(e);
                if (result.Count >= take) return result;
            }
        }
        return result;
    }
}

public sealed record VmRecordRef(int Vmid, string Name);

public sealed record PortalUser(string Oid, string Name, string Upn, bool IsAdmin)
{
    public static PortalUser? From(System.Security.Claims.ClaimsPrincipal p)
    {
        var oid = p.FindFirst("oid")?.Value;
        if (oid is null || p.Identity?.IsAuthenticated != true) return null;
        var admin = p.IsInRole(Roles.Admin);
        if (!admin && !p.IsInRole(Roles.User)) return null;
        return new(oid, p.FindFirst("name")?.Value ?? "", p.FindFirst("upn")?.Value ?? "", admin);
    }
}
