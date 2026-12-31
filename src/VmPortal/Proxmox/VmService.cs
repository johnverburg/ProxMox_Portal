using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using VmPortal.Core;

namespace VmPortal.Proxmox;

/// <summary>Internal record. Node must never leave the server; the API maps to VmDto.</summary>
public sealed record VmRecord(int Vmid, string Name, string Node, string Status, string? Uid, double Cpu, int Cores, long Mem, long MaxMem,
    long Disk, long Uptime, string[] Tags, string? Lock, bool Template, bool HighAvailability)
{
    public VmRecordRef Ref => new(Vmid, Name);
    public string Path => $"nodes/{Node}/qemu/{Vmid}";
}

public sealed record VmDto(int Vmid, string Name, string Status, double Cpu, int Cores, long Mem, long MaxMem, long Disk, long Uptime,
    string[] Tags, string? Lock, bool Template, bool Busy);

/// <summary>MaxMem is 0 when the service account may not see the load of the hosts (Sys.Audit on /nodes).</summary>
public sealed record NodeLoad(string Name, double Cpu, long Mem, long MaxMem);

public sealed record Snapshot(DateTime At, IReadOnlyList<VmRecord> Vms, NodeLoad[] Online);

/// <summary>Keeps host names and addresses out of everything that is sent to the browser.</summary>
public sealed class HostNameFilter(ProxmoxOptions o)
{
    volatile Regex _names = Build(o.Hosts.Select(h => h.Split(':')[0]));
    string[] _nodes = [];
    static readonly Regex Upid = new(@"UPID:\S+", RegexOptions.Compiled);
    static readonly Regex Ip = new(@"(?<![\d.])\d{1,3}(\.\d{1,3}){3}(:\d+)?(?![\d.])", RegexOptions.Compiled);

    static Regex Build(IEnumerable<string> names)
    {
        // Longest first, so a full name is replaced before its short form.
        var all = names.SelectMany(n => new[] { n, n.Split('.')[0] }).Where(n => n.Length > 0 && !int.TryParse(n, out _)).Distinct()
            .OrderByDescending(n => n.Length).Select(Regex.Escape).ToArray();
        return all.Length == 0 ? new Regex("(?!)") : new Regex(@"(?<![\w-])(" + string.Join('|', all) + @")(?![\w-])", RegexOptions.IgnoreCase);
    }

    public void SetNodes(string[] nodes)
    {
        if (nodes.SequenceEqual(_nodes)) return;
        _nodes = nodes;
        _names = Build(nodes.Concat(o.Hosts.Select(h => h.Split(':')[0])));
    }

    public string Clean(string text) => Ip.Replace(_names.Replace(Upid.Replace(text, "taak"), "host"), "[adres]");
}

/// <summary>The one place that decides which VMs somebody may see. Every endpoint goes through ListAsync or RequireAsync.</summary>
public sealed class VmService(ProxmoxClient pve, Store store, HostNameFilter filter, ILogger<VmService> log)
{
    readonly SemaphoreSlim _gate = new(1, 1);
    volatile Snapshot? _cache;

    public void Invalidate() => _cache = null;

    /// <summary>
    /// Proxmox gives no name, size or status for a VM until its host has reported it, about ten seconds after creation.
    /// Until then the portal uses what it asked for itself, so the new VM is recognisable in the list.
    /// </summary>
    readonly ConcurrentDictionary<int, (string Name, int Cores, long Mem, DateTime At)> _new = new();
    public void Expect(int vmid, string name, int cores, long mem)
    {
        foreach (var old in _new.Where(n => n.Value.At < DateTime.UtcNow.AddMinutes(-10))) _new.TryRemove(old);
        _new[vmid] = (name, cores, mem, DateTime.UtcNow);
    }
    /// <summary>Created moments ago, and its host has not reported it yet.</summary>
    public bool IsArriving(VmRecord v) => v.Status == "unknown" && _new.TryGetValue(v.Vmid, out var n) && n.At > DateTime.UtcNow.AddMinutes(-2);

    VmRecord Known(VmRecord v, bool named) => !named && _new.TryGetValue(v.Vmid, out var n) ? v with { Name = n.Name, Cores = n.Cores, MaxMem = n.Mem } : v;

    public async Task<Snapshot> InventoryAsync(CancellationToken ct)
    {
        if (_cache is { } c && c.At > DateTime.UtcNow.AddSeconds(-2)) return c;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache is { } again && again.At > DateTime.UtcNow.AddSeconds(-2)) return again;
            var rows = (await pve.GetAsync("cluster/resources", ct)).Items().ToList();
            var nodes = rows.Where(r => r.Str("type") == "node").ToList();
            filter.SetNodes([.. nodes.Select(n => n.Str("node")!).Order()]);
            var vms = rows.Where(r => r.Str("type") == "qemu").Select(r => Known(new VmRecord(
                (int)r.Num("vmid"), r.Str("name") ?? $"VM {r.Str("vmid")}", r.Str("node")!, r.Str("status") ?? "unknown", r.Str("uid"),
                r.Dbl("cpu"), (int)r.Num("maxcpu"), r.Num("mem"), r.Num("maxmem"), r.Num("maxdisk"), r.Num("uptime"),
                (r.Str("tags") ?? "").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries), r.Str("lock"), r.Num("template") == 1, r.Str("hastate") is not null), r.Str("name") is not null))
                .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var snap = new Snapshot(DateTime.UtcNow, vms, [.. nodes.Where(n => n.Str("status") == "online").Select(n => new NodeLoad(n.Str("node")!, n.Dbl("cpu"), n.Num("mem"), n.Num("maxmem")))]);
            await BindIdentitiesAsync(vms, ct);
            return _cache = snap;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// VMs from before 9.3 get their uid at their next configuration change. A grant without uid follows along only
    /// when the SMBIOS UUID proves it is still the same VM; a recreated VM with the same number gets no access.
    /// </summary>
    async Task BindIdentitiesAsync(List<VmRecord> vms, CancellationToken ct)
    {
        var open = store.Read(s => s.Users.Values.SelectMany(u => u.Grants).Where(g => g.Uid is null && g.SmbiosId is not null)
            .Select(g => (g.Vmid, g.SmbiosId)).Distinct().ToArray());
        foreach (var (vmid, smbios) in open)
        {
            if (vms.FirstOrDefault(v => v.Vmid == vmid) is not { Uid: { } uid } vm) continue;
            string? now;
            try { now = await SmbiosAsync(vm, ct); } catch (ProxmoxException) { continue; }
            if (now is null) continue;
            var same = now == smbios;
            store.Update(s =>
            {
                foreach (var u in s.Users.Values)
                {
                    var i = u.Grants.FindIndex(g => g.Vmid == vmid && g.Uid is null && g.SmbiosId == smbios);
                    if (i < 0) continue;
                    if (same) u.Grants[i] = u.Grants[i] with { Uid = uid }; else { u.Grants.RemoveAt(i); u.Version++; }
                }
                return true;
            });
            if (!same) log.LogWarning("VM {Vmid} is opnieuw aangemaakt; oude rechten zijn vervallen", vmid);
        }
    }

    public async Task<string?> SmbiosAsync(VmRecord vm, CancellationToken ct)
    {
        var raw = (await pve.GetAsync($"{vm.Path}/config", ct)).Str("smbios1");
        return raw?.Split(',').FirstOrDefault(p => p.StartsWith("uuid=", StringComparison.Ordinal))?[5..].ToLowerInvariant();
    }

    // Number and identity must both match: a reused number or a restored copy never inherits access.
    public static bool Matches(Grant g, VmRecord v) => g.Vmid == v.Vmid && g.Uid == v.Uid;

    public async Task<List<VmRecord>> ListAsync(PortalUser user, CancellationToken ct)
    {
        var all = (await InventoryAsync(ct)).Vms;
        if (user.IsAdmin) return [.. all];
        var grants = store.GrantsOf(user.Oid);
        return [.. all.Where(v => !v.Template && grants.Any(g => Matches(g, v)))];
    }

    /// <summary>"No access" and "does not exist" give exactly the same answer.</summary>
    public async Task<VmRecord> RequireAsync(PortalUser user, int vmid, CancellationToken ct) =>
        (await ListAsync(user, ct)).FirstOrDefault(v => v.Vmid == vmid) ?? throw PortalException.NotFound();
}
