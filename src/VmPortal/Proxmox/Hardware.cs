using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using VmPortal.Core;

namespace VmPortal.Proxmox;

public sealed record ConfigItem(string Key, string? Value, string? Pending, bool Delete);
public sealed record HardwareView(string Digest, List<ConfigItem> Items, Dictionary<int, string> VlanNames);
public sealed record StorageChoice(string Id, long Free, long Total);
public sealed record NamedChoice(string Id, string? Text);
public sealed record HardwareChoices(List<StorageChoice> Storages, List<NamedChoice> Isos, List<string> Bridges, List<NamedChoice> Pci, List<NamedChoice> Usb)
{
    public List<string> IsoStorages { get; init; } = [];
    /// <summary>The only values somebody may choose; null = free.</summary>
    public int[]? Vlans { get; init; }
    public string[]? Models { get; init; }
}

public sealed record CpuRequest(int Sockets, int Cores, string? Type, string? Digest);
public sealed record MemoryRequest(int MemoryMb, int? MinimumMb, string? Digest);
public sealed record AddDiskRequest(string Bus, string Storage, int SizeGb, bool Discard, bool Ssd, string? Cache, string? Digest);
public sealed record EditDiskRequest(int AddGb, bool? Discard, bool? Ssd, bool? Backup, string? Cache, string? Digest);
public sealed record AttachDiskRequest(string Unused, string Bus, string? Digest);
public sealed record NetRequest(string Model, string Bridge, int? Vlan, bool Firewall, bool Disconnected, string? Digest);
public sealed record CdRequest(string? Iso, string? Digest);
public sealed record DeviceRequest(string Type, string? Id, string? Storage, string? Digest);
public sealed record OptionsRequest(string? Name, string? Description, bool? OnBoot, bool? Agent, string? Display, string? OsType,
    string? Bios, string? Machine, string[]? BootOrder, string? Digest);
/// <summary>Choices are the existing tags somebody may add or remove; Tags are on the VM now.</summary>
public sealed record TagsView(string[] Tags, string[] Choices);
public sealed record TagsRequest(string[]? Add, string[]? Remove);
public sealed record NewDisk(int SizeGb, bool Discard, bool IoThread, bool Backup, string? Cache);
public sealed record CreateRequest(string Name, string OsType, string Iso, string? VirtioIso, string? Display, string Machine, string Bios, bool Efi, bool Tpm,
    NewDisk[] Disks, int Sockets, int Cores, string CpuType, int MemoryMb, int Vlan, bool Start);
public sealed record CreateChoices(string IsoStorage, string DiskStorage, string Bridge, int[] Vlans, Dictionary<int, string> VlanNames, List<NamedChoice> Isos, string[] CpuTypes, Limits? Limits, int? Left);
public sealed record CloneRequest(string Name, string? Storage, bool Linked);

/// <summary>
/// Builds every Proxmox configuration value itself from typed input. Raw configuration text from the browser is never
/// passed on: with it, somebody could attach another VM's disk to their own VM.
/// </summary>
public sealed partial class HardwareService(ProxmoxClient pve, VmService vms, TaskTracker tasks, Store store, AuditLog audit, ILogger<HardwareService> log)
{
    [GeneratedRegex(@"^(scsi([0-9]|[12][0-9]|30)|sata[0-5]|virtio([0-9]|1[0-5])|ide[0-3])\z")] private static partial Regex DriveKey();
    [GeneratedRegex(@"^net([0-9]|[12][0-9]|3[01])\z")] private static partial Regex NetKey();
    [GeneratedRegex(@"^(unused\d{1,3}|efidisk0|tpmstate0)\z")] private static partial Regex OtherDiskKey();
    [GeneratedRegex(@"^(hostpci\d{1,2}|usb\d{1,2}|serial[0-3]|rng0)\z")] private static partial Regex DeviceKey();
    [GeneratedRegex(@"^(?=.{1,63}\z)[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*\z")] private static partial Regex VmName();

    static readonly string[] Shown = ["name", "description", "sockets", "cores", "vcpus", "cpu", "numa", "memory", "balloon", "bios", "machine",
        "ostype", "scsihw", "vga", "agent", "onboot", "boot", "tablet", "hotplug", "protection", "audio0"];
    static readonly Dictionary<string, int> BusSize = new() { ["scsi"] = 31, ["virtio"] = 16, ["sata"] = 6, ["ide"] = 4 };
    static readonly string[] CpuTypes = ["host", "x86-64-v2-AES", "x86-64-v3", "x86-64-v4", "kvm64"];
    static readonly string[] CacheModes = ["none", "writeback"];
    const string DefaultCache = "writeback";
    /// <summary>The only controller for new VMs. Changing it on an installed VM usually stops that VM from booting.</summary>
    const string ScsiController = "virtio-scsi-single";
    static readonly string[] NetModels = ["virtio", "e1000", "e1000e", "rtl8139", "vmxnet3"];
    static readonly string[] Displays = ["std", "virtio", "virtio-gl", "qxl", "vmware", "cirrus", "serial0"];
    static readonly string[] OsTypes = ["l26", "win11", "win10", "win8", "other"];
    static readonly string[] Machines = ["q35", "pc"];

    readonly ConcurrentDictionary<int, SemaphoreSlim> _locks = new();

    static bool IsShown(string key) => Shown.Contains(key) || DriveKey().IsMatch(key) || NetKey().IsMatch(key) || OtherDiskKey().IsMatch(key) || DeviceKey().IsMatch(key);

    static string Pick(string? value, string[] allowed, string what) =>
        value is not null && allowed.Contains(value) ? value : throw PortalException.Bad($"Ongeldige keuze voor {what}.");

    static void Range(long value, long min, long max, string what)
    {
        if (value < min || value > max) throw PortalException.Bad($"{what} moet tussen {min} en {max} liggen.");
    }

    // ---------- reading ----------

    async Task<List<ConfigItem>> PendingAsync(VmRecord vm, CancellationToken ct) =>
        [.. (await pve.GetAsync($"{vm.Path}/pending", ct)).Items().Select(i => new ConfigItem(i.Str("key") ?? "", i.Str("value"), i.Str("pending"), i.Num("delete") > 0))];

    public async Task<HardwareView> ViewAsync(VmRecord vm, CancellationToken ct)
    {
        var config = await pve.GetAsync($"{vm.Path}/config", ct);
        var items = await PendingAsync(vm, ct);
        return new(config.Str("digest") ?? "", [.. items.Where(i => IsShown(i.Key))], store.Policy.VlanNames ?? []);
    }

    public async Task<HardwareChoices> ChoicesAsync(string node, CancellationToken ct)
    {
        var storages = (await pve.GetAsync($"nodes/{node}/storage?enabled=1", ct)).Items().Where(s => s.Num("active") == 1).ToList();
        bool Has(System.Text.Json.Nodes.JsonNode s, string c) => (s.Str("content") ?? "").Split(',').Contains(c);
        var isos = new List<NamedChoice>();
        foreach (var s in storages.Where(s => Has(s, "iso")))
        {
            var content = await pve.GetAsync($"nodes/{node}/storage/{s.Str("storage")}/content?content=iso", ct);
            isos.AddRange(content.Items().Select(i => i.Str("volid")).OfType<string>().Select(v => new NamedChoice(v, v[(v.LastIndexOf('/') + 1)..])));
        }
        var bridges = (await pve.GetAsync($"nodes/{node}/network?type=any_bridge", ct)).Items().Select(b => b.Str("iface")).OfType<string>().Order().ToList();
        async Task<List<NamedChoice>> Mapping(string kind) =>
            [.. (await pve.GetAsync($"cluster/mapping/{kind}", ct)).Items().Where(m => m.Str("id") is not null).Select(m => new NamedChoice(m.Str("id")!, m.Str("description")))];
        return new(
            [.. storages.Where(s => Has(s, "images")).Select(s => new StorageChoice(s.Str("storage")!, s.Num("avail"), s.Num("total")))],
            [.. isos.OrderBy(i => i.Text, StringComparer.OrdinalIgnoreCase)], bridges, await Mapping("pci"), await Mapping("usb"))
        { IsoStorages = [.. storages.Where(s => Has(s, "iso")).Select(s => s.Str("storage")!)] };
    }

    /// <summary>What this person may choose on a VM: users only get the fixed values an administrator has set.</summary>
    public async Task<HardwareChoices> ChoicesForAsync(PortalUser user, string node, CancellationToken ct)
    {
        var c = await ChoicesAsync(node, ct);
        if (user.IsAdmin) return c;
        var p = store.Policy;
        return c with
        {
            Storages = [.. c.Storages.Where(s => p.DiskStorage is null || s.Id == p.DiskStorage)],
            Isos = [.. c.Isos.Where(i => p.IsoStorage is null || i.Id.StartsWith(p.IsoStorage + ":", StringComparison.Ordinal))],
            Bridges = [.. c.Bridges.Where(b => p.Bridge is null || b == p.Bridge)],
            Vlans = p.Vlans is { Length: > 0 } ? p.Vlans : null,
            Models = p.Bridge is null ? null : ["virtio"],
        };
    }

    /// <summary>Values that are already on the card may stay, so a user can still unplug the cable of an older card.</summary>
    void CheckNetPolicy(PortalUser user, NetRequest r, string? model = null, string? bridge = null, int? vlan = null, bool exists = false)
    {
        if (user.IsAdmin) return;
        var p = store.Policy;
        if (p.Bridge is not null && r.Bridge != p.Bridge && !(exists && r.Bridge == bridge)) throw new PortalException(403, "Dit netwerk mag je niet kiezen.");
        if (p.Bridge is not null && r.Model != "virtio" && !(exists && r.Model == model)) throw new PortalException(403, "Alleen een netwerkkaart van het type VirtIO is toegestaan.");
        if (p.Vlans is { Length: > 0 } && !(r.Vlan is { } v && p.Vlans.Contains(v)) && !(exists && r.Vlan == vlan && r.Bridge == bridge)) throw new PortalException(403, "Dit VLAN mag je niet kiezen.");
    }

    // ---------- changing ----------

    delegate Task<Dictionary<string, string>> Change(Dictionary<string, string> current, List<ConfigItem> items);

    /// <summary>Runs one change at a time per VM, against the freshest configuration, guarded by Proxmox' own digest.</summary>
    async Task<PortalTask> ApplyAsync(PortalUser user, VmRecord vm, string title, string detail, string? digest, Change change, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(vm.Vmid, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (tasks.IsBusy(vm.Vmid)) throw new PortalException(409, "Er loopt nog een taak voor deze VM. Wacht tot die klaar is.");
            var items = await PendingAsync(vm, ct);
            // The effective future configuration: pending values win, pending deletes are gone.
            var current = items.Where(i => !i.Delete && (i.Pending ?? i.Value) is not null).ToDictionary(i => i.Key, i => (i.Pending ?? i.Value)!);
            var form = await change(current, items);
            string? upid;
            try
            {
                if (form.Remove("#resize", out var disk))
                    upid = (await pve.PutAsync($"{vm.Path}/resize", new() { ["disk"] = disk, ["size"] = form["size"] }, ct))?.ToString();
                else
                {
                    if (!string.IsNullOrEmpty(digest)) form["digest"] = digest;
                    upid = (await pve.PostAsync($"{vm.Path}/config", form, ct))?.ToString();
                }
            }
            catch (ProxmoxException ex)
            {
                audit.Write(user, title, vm.Ref, detail, "geweigerd door platform");
                if (ex.Message.Contains("detected modified configuration", StringComparison.Ordinal))
                    throw new PortalException(409, "De hardware is intussen door iemand anders gewijzigd. Vernieuw de pagina en probeer het opnieuw.");
                throw;
            }
            audit.Write(user, title, vm.Ref, detail, "gestart");
            return tasks.Track(user, vm.Ref, vm.Node, title, upid);
        }
        finally { gate.Release(); }
    }

    static Task<Dictionary<string, string>> Form(params (string, string)[] values) => Task.FromResult(values.ToDictionary(v => v.Item1, v => v.Item2));

    void CheckLimit(PortalUser user, long value, Func<Limits, int?> limit, string what, long before = 0)
    {
        if (user.IsAdmin || limit(store.Limits) is not { } max || value <= max || value <= before) return;
        throw new PortalException(403, $"Dit gaat over de limiet van {max} {what} per VM. Vraag een beheerder om meer ruimte.");
    }

    static string Free(string prefix, int count, List<ConfigItem> items)
    {
        for (var i = 0; i < count; i++) if (items.All(x => x.Key != prefix + i)) return prefix + i;
        throw PortalException.Bad("Er is geen vrije aansluiting meer van dit type.");
    }

    public Task<PortalTask> CpuAsync(PortalUser user, VmRecord vm, CpuRequest r, CancellationToken ct)
    {
        Range(r.Sockets, 1, 4, "Aantal sockets");
        Range(r.Cores, 1, 512, "Aantal cores");
        return ApplyAsync(user, vm, "CPU wijzigen", $"{r.Sockets}×{r.Cores} {r.Type}", r.Digest, (cur, _) =>
        {
            CheckLimit(user, r.Sockets * r.Cores, l => l.MaxCores, "cores", Int(cur, "sockets", 1) * Int(cur, "cores", 1));
            var form = new Dictionary<string, string> { ["sockets"] = r.Sockets.ToString(), ["cores"] = r.Cores.ToString() };
            var parts = (cur.GetValueOrDefault("cpu") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
            var old = parts.FirstOrDefault(p => !p.Contains('=') || p.StartsWith("cputype=", StringComparison.Ordinal))?.Replace("cputype=", "");
            // An unusual type set in Proxmox itself may stay, but cannot be newly chosen here.
            if (r.Type is { Length: > 0 } && r.Type != old)
                form["cpu"] = string.Join(',', parts.Where(p => p.Contains('=') && !p.StartsWith("cputype=", StringComparison.Ordinal)).Prepend(Pick(r.Type, CpuTypes, "CPU-type")));
            return Task.FromResult(form);
        }, ct);
    }

    static long Int(Dictionary<string, string> c, string key, long fallback) => long.TryParse(c.GetValueOrDefault(key), out var v) ? v : fallback;

    public Task<PortalTask> MemoryAsync(PortalUser user, VmRecord vm, MemoryRequest r, CancellationToken ct)
    {
        Range(r.MemoryMb, 16, 4 * 1024 * 1024, "Geheugen (MB)");
        if (r.MinimumMb is { } min) Range(min, 0, r.MemoryMb, "Minimumgeheugen (MB)");
        return ApplyAsync(user, vm, "Geheugen wijzigen", $"{r.MemoryMb} MB", r.Digest, (cur, _) =>
        {
            var before = long.TryParse((cur.GetValueOrDefault("memory") ?? "").Replace("current=", ""), out var b) ? b : 512;
            CheckLimit(user, r.MemoryMb, l => l.MaxMemoryMb, "MB geheugen", before);
            var form = new Dictionary<string, string> { ["memory"] = r.MemoryMb.ToString() };
            if (r.MinimumMb is { } m) form["balloon"] = m.ToString();
            else if (Int(cur, "balloon", 0) > r.MemoryMb) form["balloon"] = r.MemoryMb.ToString();
            return Task.FromResult(form);
        }, ct);
    }

    static bool IsCdrom(string value) => value.Split(',').Contains("media=cdrom");

    public static double SizeGb(string value)
    {
        var m = Regex.Match(value, @"(?:^|,)size=(\d+(?:\.\d+)?)([KMGT]?)(?:,|\z)");
        if (!m.Success) return 0;
        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch { "T" => n * 1024, "G" => n, "M" => n / 1024, "K" => n / 1048576, _ => n / 1073741824 };
    }

    static double TotalDisk(Dictionary<string, string> cur) => cur.Where(c => DriveKey().IsMatch(c.Key) && !IsCdrom(c.Value)).Sum(c => SizeGb(c.Value));

    async Task<string> StorageAsync(PortalUser user, string node, string? id, CancellationToken ct) =>
        (await ChoicesForAsync(user, node, ct)).Storages.Any(s => s.Id == id) ? id! : throw PortalException.Bad("Deze opslag is niet beschikbaar.");

    static string CacheValue(string? cache) => Pick(cache ?? DefaultCache, CacheModes, "cache") == "none" ? "" : ",cache=" + (cache ?? DefaultCache);

    public Task<PortalTask> AddDiskAsync(PortalUser user, VmRecord vm, AddDiskRequest r, CancellationToken ct)
    {
        Range(r.SizeGb, 1, 128 * 1024, "Schijfgrootte (GB)");
        Pick(r.Bus, [.. BusSize.Keys], "bus");
        return ApplyAsync(user, vm, "Schijf toevoegen", $"{r.SizeGb} GB op {r.Storage}", r.Digest, async (cur, items) =>
        {
            CheckLimit(user, (long)Math.Ceiling(TotalDisk(cur)) + r.SizeGb, l => l.MaxDiskGb, "GB schijfruimte");
            var value = $"{await StorageAsync(user, vm.Node, r.Storage, ct)}:{r.SizeGb}";
            if (r.Discard) value += ",discard=on";
            if (r.Ssd && r.Bus != "virtio") value += ",ssd=1";
            if (r.Bus == "virtio" || r.Bus == "scsi" && cur.GetValueOrDefault("scsihw") == ScsiController) value += ",iothread=1";
            value += CacheValue(r.Cache);
            return new() { [Free(r.Bus, BusSize[r.Bus], items)] = value };
        }, ct);
    }

    public Task<PortalTask> EditDiskAsync(PortalUser user, VmRecord vm, string key, EditDiskRequest r, CancellationToken ct)
    {
        if (!DriveKey().IsMatch(key)) throw PortalException.Bad("Onbekende schijf.");
        Range(r.AddGb, 0, 128 * 1024, "Uitbreiding (GB)");
        return ApplyAsync(user, vm, "Schijf wijzigen", r.AddGb > 0 ? $"{key} +{r.AddGb} GB" : key, r.Digest, (cur, _) =>
        {
            if (!cur.TryGetValue(key, out var value) || IsCdrom(value)) throw PortalException.Bad("Onbekende schijf.");
            if (r.AddGb > 0)
            {
                CheckLimit(user, (long)Math.Ceiling(TotalDisk(cur)) + r.AddGb, l => l.MaxDiskGb, "GB schijfruimte");
                return Form(("#resize", key), ("size", $"+{r.AddGb}G"));
            }
            // Keep the current value from Proxmox and change only these known switches.
            var parts = value.Split(',').ToList();
            void Set(string name, string? v)
            {
                parts.RemoveAll(p => p.StartsWith(name + "=", StringComparison.Ordinal));
                if (v is not null) parts.Add($"{name}={v}");
            }
            if (r.Discard is { } discard) Set("discard", discard ? "on" : null);
            if (r.Ssd is { } ssd && !key.StartsWith("virtio", StringComparison.Ordinal)) Set("ssd", ssd ? "1" : null);
            if (r.Backup is { } backup) Set("backup", backup ? null : "0");
            // Another mode, set in Proxmox itself, may stay but cannot be chosen here.
            var now = parts.FirstOrDefault(p => p.StartsWith("cache=", StringComparison.Ordinal))?[6..];
            if (r.Cache is { } cache && cache != now) Set("cache", Pick(cache, CacheModes, "cache") == "none" ? null : cache);
            return Form((key, string.Join(',', parts)));
        }, ct);
    }

    public Task<PortalTask> AttachDiskAsync(PortalUser user, VmRecord vm, AttachDiskRequest r, CancellationToken ct)
    {
        Pick(r.Bus, [.. BusSize.Keys], "bus");
        return ApplyAsync(user, vm, "Schijf koppelen", r.Unused, r.Digest, (cur, items) =>
            // The volume name comes from this VM's own configuration, never from the browser.
            r.Unused is not null && r.Unused.StartsWith("unused", StringComparison.Ordinal) && cur.TryGetValue(r.Unused, out var volume)
                ? Form((Free(r.Bus, BusSize[r.Bus], items), volume.Split(',')[0] + CacheValue(null)))
                : throw PortalException.Bad("Onbekende schijf."), ct);
    }

    async Task<string> NetValueAsync(string node, NetRequest r, string? mac, IEnumerable<string>? keep, CancellationToken ct)
    {
        Pick(r.Model, NetModels, "netwerkkaart");
        if (r.Vlan is { } vlan) Range(vlan, 1, 4094, "VLAN");
        if (!(await ChoicesAsync(node, ct)).Bridges.Contains(r.Bridge)) throw PortalException.Bad("Dit netwerk is niet beschikbaar.");
        var parts = new List<string> { mac is null ? r.Model : $"{r.Model}={mac}", "bridge=" + r.Bridge };
        if (r.Vlan is not null) parts.Add("tag=" + r.Vlan);
        if (r.Firewall) parts.Add("firewall=1");
        if (r.Disconnected) parts.Add("link_down=1");
        return string.Join(',', parts.Concat(keep ?? []));
    }

    public Task<PortalTask> AddNetAsync(PortalUser user, VmRecord vm, NetRequest r, CancellationToken ct) =>
        ApplyAsync(user, vm, "Netwerkkaart toevoegen", $"{r.Bridge} VLAN {r.Vlan?.ToString() ?? "-"}", r.Digest,
            async (_, items) =>
            {
                CheckNetPolicy(user, r);
                return new() { [Free("net", 32, items)] = await NetValueAsync(vm.Node, r, null, null, ct) };
            }, ct);

    public Task<PortalTask> EditNetAsync(PortalUser user, VmRecord vm, string key, NetRequest r, CancellationToken ct)
    {
        if (!NetKey().IsMatch(key)) throw PortalException.Bad("Onbekende netwerkkaart.");
        return ApplyAsync(user, vm, "Netwerkkaart wijzigen", $"{key} {r.Bridge} VLAN {r.Vlan?.ToString() ?? "-"}", r.Digest, async (cur, _) =>
        {
            if (!cur.TryGetValue(key, out var value)) throw PortalException.Bad("Onbekende netwerkkaart.");
            var parts = value.Split(',');
            var mac = parts.Select(p => p.Split('=')).FirstOrDefault(p => p.Length == 2 && NetModels.Contains(p[0]))?[1];
            string? Now(string name) => parts.FirstOrDefault(p => p.StartsWith(name + "=", StringComparison.Ordinal))?[(name.Length + 1)..];
            CheckNetPolicy(user, r, NetModels.FirstOrDefault(m => parts[0] == m || Now(m) is not null), Now("bridge"), int.TryParse(Now("tag"), out var tag) ? tag : null, true);
            var keep = parts.Where(p => p.StartsWith("mtu=", StringComparison.Ordinal) || p.StartsWith("queues=", StringComparison.Ordinal)
                || p.StartsWith("rate=", StringComparison.Ordinal) || p.StartsWith("trunks=", StringComparison.Ordinal));
            return new() { [key] = await NetValueAsync(vm.Node, r, mac, keep, ct) };
        }, ct);
    }

    async Task<string> CdValueAsync(PortalUser user, string node, string? iso, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(iso)) return "none,media=cdrom";
        return (await ChoicesForAsync(user, node, ct)).Isos.Any(i => i.Id == iso) ? iso + ",media=cdrom" : throw PortalException.Bad("Dit ISO-bestand is niet beschikbaar.");
    }

    public Task<PortalTask> SetCdAsync(PortalUser user, VmRecord vm, string key, CdRequest r, CancellationToken ct)
    {
        if (!DriveKey().IsMatch(key)) throw PortalException.Bad("Onbekend cd-station.");
        return ApplyAsync(user, vm, "Cd wisselen", string.IsNullOrEmpty(r.Iso) ? "leeg" : r.Iso, r.Digest, async (cur, _) =>
            cur.TryGetValue(key, out var value) && IsCdrom(value)
                ? new() { [key] = await CdValueAsync(user, vm.Node, r.Iso, ct) }
                : throw PortalException.Bad("Onbekend cd-station."), ct);
    }

    public Task<PortalTask> AddDeviceAsync(PortalUser user, VmRecord vm, DeviceRequest r, CancellationToken ct) =>
        ApplyAsync(user, vm, "Apparaat toevoegen", $"{r.Type} {r.Id}", r.Digest, async (cur, items) =>
        {
            void Single(string key) { if (items.Any(i => i.Key == key)) throw PortalException.Bad("Dit apparaat is al aanwezig."); }
            switch (r.Type)
            {
                case "cdrom":
                    var q35 = (cur.GetValueOrDefault("machine") ?? "").Contains("q35");
                    return new() { [q35 ? Free("sata", 6, items) : Free("ide", 4, items)] = await CdValueAsync(user, vm.Node, r.Id, ct) };
                case "pci" or "usb":
                    var choices = await ChoicesAsync(vm.Node, ct);
                    if ((r.Type == "pci" ? choices.Pci : choices.Usb).All(c => c.Id != r.Id)) throw PortalException.Bad("Dit apparaat is niet beschikbaar.");
                    if (r.Type == "usb") return new() { [Free("usb", 5, items)] = "mapping=" + r.Id };
                    return new() { [Free("hostpci", 16, items)] = "mapping=" + r.Id + ((cur.GetValueOrDefault("machine") ?? "").Contains("q35") ? ",pcie=1" : "") };
                case "serial": return new() { [Free("serial", 4, items)] = "socket" };
                case "rng": Single("rng0"); return new() { ["rng0"] = "source=/dev/urandom" };
                case "efi": Single("efidisk0"); return new() { ["efidisk0"] = await StorageAsync(user, vm.Node, r.Storage, ct) + ":1,efitype=4m,pre-enrolled-keys=1" };
                case "tpm": Single("tpmstate0"); return new() { ["tpmstate0"] = await StorageAsync(user, vm.Node, r.Storage, ct) + ":1,version=v2.0" };
                default: throw PortalException.Bad("Onbekend apparaattype.");
            }
        }, ct);

    public Task<PortalTask> RemoveAsync(PortalUser user, VmRecord vm, string key, string? digest, CancellationToken ct)
    {
        if (!DriveKey().IsMatch(key) && !NetKey().IsMatch(key) && !OtherDiskKey().IsMatch(key) && !DeviceKey().IsMatch(key))
            throw PortalException.Bad("Dit onderdeel kan niet worden verwijderd.");
        // A removed disk first becomes "unused"; only removing the unused entry destroys the data.
        var destroys = key.StartsWith("unused", StringComparison.Ordinal);
        return ApplyAsync(user, vm, destroys ? "Schijf definitief wissen" : "Hardware verwijderen", key, digest, (cur, _) =>
            cur.ContainsKey(key) ? Form(("delete", key)) : throw PortalException.Bad("Dit onderdeel bestaat niet (meer)."), ct);
    }

    public Task<PortalTask> RevertAsync(PortalUser user, VmRecord vm, string key, CancellationToken ct)
    {
        if (!IsShown(key)) throw PortalException.Bad("Onbekend onderdeel.");
        return ApplyAsync(user, vm, "Wachtende wijziging terugdraaien", key, null, (_, items) =>
            items.Any(i => i.Key == key && (i.Pending is not null || i.Delete)) ? Form(("revert", key)) : throw PortalException.Bad("Er is niets om terug te draaien."), ct);
    }

    public Task<PortalTask> OptionsAsync(PortalUser user, VmRecord vm, OptionsRequest r, CancellationToken ct) =>
        ApplyAsync(user, vm, "Opties wijzigen", string.Join(", ", Changed(r)), r.Digest, (cur, _) =>
        {
            var form = new Dictionary<string, string>();
            if (r.Name is not null) form["name"] = CheckName(r.Name);
            if (r.Description is not null) form["description"] = r.Description.Length <= 8000 ? r.Description : throw PortalException.Bad("De notitie is te lang.");
            if (r.OnBoot is { } boot) form["onboot"] = boot ? "1" : "0";
            if (r.Agent is { } agent)
                form["agent"] = string.Join(',', (cur.GetValueOrDefault("agent") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Where(p => p.Contains('=') && !p.StartsWith("enabled=", StringComparison.Ordinal)).Prepend("enabled=" + (agent ? 1 : 0)));
            if (r.Display is not null) form["vga"] = Pick(r.Display, Displays, "beeldscherm");
            if (r.OsType is not null) form["ostype"] = Pick(r.OsType, OsTypes, "besturingssysteem");
            if (r.Bios is not null) form["bios"] = Pick(r.Bios, ["seabios", "ovmf"], "firmware");
            if (r.Machine is not null) form["machine"] = Pick(r.Machine, Machines, "machinetype");
            if (r.BootOrder is not null)
            {
                if (r.BootOrder.Any(k => !cur.ContainsKey(k) || !(DriveKey().IsMatch(k) || NetKey().IsMatch(k))) || r.BootOrder.Distinct().Count() != r.BootOrder.Length)
                    throw PortalException.Bad("Ongeldige opstartvolgorde.");
                form["boot"] = "order=" + string.Join(';', r.BootOrder);
            }
            return form.Count > 0 ? Task.FromResult(form) : throw PortalException.Bad("Er is niets gewijzigd.");
        }, ct);

    static string[] SplitTags(string? tags) => (tags ?? "").Split([';', ',', ' '], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The tags that exist and that the service account may set, according to Proxmox itself. Registered tags are not among them.</summary>
    async Task<string[]> AllowedTagsAsync(CancellationToken ct) =>
        [.. ((await pve.GetAsync("cluster/options", ct)) as System.Text.Json.Nodes.JsonObject)?["allowed-tags"].Items().Select(t => t.ToString()).Order(StringComparer.OrdinalIgnoreCase) ?? Enumerable.Empty<string>()];

    public async Task<TagsView> TagsAsync(VmRecord vm, CancellationToken ct) =>
        new(SplitTags((await pve.GetAsync($"{vm.Path}/config", ct)).Str("tags")), await AllowedTagsAsync(ct));

    /// <summary>Only existing tags: Proxmox would create an unknown one without asking, so it is refused here.</summary>
    public async Task<PortalTask> SetTagsAsync(PortalUser user, VmRecord vm, TagsRequest r, CancellationToken ct)
    {
        string[] add = [.. (r.Add ?? []).Distinct()], remove = [.. (r.Remove ?? []).Distinct()];
        var allowed = await AllowedTagsAsync(ct);
        if (add.Concat(remove).Any(t => !allowed.Contains(t))) throw PortalException.Bad("Deze tag bestaat niet of mag je niet gebruiken.");
        var detail = string.Join(", ", add.Select(t => "+" + t).Concat(remove.Select(t => "-" + t)));
        return await ApplyAsync(user, vm, "Tags wijzigen", detail, null, (cur, _) =>
        {
            var now = SplitTags(cur.GetValueOrDefault("tags"));
            string[] next = [.. now.Except(remove).Union(add)];
            if (next.ToHashSet().SetEquals(now)) throw PortalException.Bad("Er is niets gewijzigd.");
            return next.Length == 0 ? Form(("delete", "tags")) : Form(("tags", string.Join(';', next)));
        }, ct);
    }

    static IEnumerable<string> Changed(OptionsRequest r) => typeof(OptionsRequest).GetProperties()
        .Where(p => p.Name != nameof(r.Digest) && p.GetValue(r) is not null).Select(p => p.Name);

    static string CheckName(string? name) => name is not null && VmName().IsMatch(name) ? name
        : throw PortalException.Bad("Gebruik voor de naam alleen letters, cijfers, streepjes en punten (maximaal 63 tekens).");

    // ---------- create (with permission), clone and delete (admin only) ----------

    static readonly string[] CreateOs = ["l26", "win11", "win10", "other"];
    readonly SemaphoreSlim _createGate = new(1, 1);
    /// <summary>VMs started moments ago. Replaced as a whole, and only inside _createGate, so it can be read anywhere.</summary>
    volatile Recent[] _recent = [];
    sealed record Recent(DateTime At, int Vmid, string Node, long Mem);
    void Remember(int vmid, string node = "", long mem = 0) => _recent = [.. _recent.Where(r => r.At > DateTime.UtcNow.AddMinutes(-2)), new(DateTime.UtcNow, vmid, node, mem)];

    /// <summary>The first free number according to Proxmox. Numbers handed out moments ago are skipped, because Proxmox may not know those VMs yet.</summary>
    async Task<int> NewIdAsync(CancellationToken ct)
    {
        var id = int.Parse((await pve.GetAsync("cluster/nextid", ct))!.ToString());
        for (var tries = 0; _recent.Any(r => r.Vmid == id); tries++)
        {
            id++;
            try { await pve.GetAsync($"cluster/nextid?vmid={id}", ct); }
            catch (ProxmoxException ex) when (ex.Status is 400 or 500 && tries < 50) { Remember(id); }
        }
        return id;
    }

    /// <summary>
    /// Hosts are not shown, so the portal places a new VM itself: on the online host whose busiest part (processor or memory) is
    /// least loaded and that has room for it. Without the right to see the load it counts the memory handed out.
    /// </summary>
    async Task<string[]> PlacementAsync(long memory, CancellationToken ct)
    {
        var inv = await vms.InventoryAsync(ct);
        if (inv.Online.Length == 0) throw new PortalException(503, "Er is geen plek om een VM te plaatsen.");
        long Coming(string node) => _recent.Where(r => r.At > DateTime.UtcNow.AddMinutes(-2) && r.Node == node).Sum(r => r.Mem);
        if (inv.Online.Any(n => n.MaxMem == 0))
            return [.. inv.Online.OrderBy(n => inv.Vms.Where(v => v.Node == n.Name && v.Status == "running").Sum(v => v.MaxMem) + Coming(n.Name)).Select(n => n.Name)];
        var fits = inv.Online.Where(n => n.Mem + Coming(n.Name) + memory <= n.MaxMem).ToList();
        if (fits.Count == 0) throw new PortalException(409, "Geen enkele host heeft genoeg vrij geheugen voor deze VM.");
        return [.. fits.OrderBy(n => Math.Max(n.Cpu, (double)(n.Mem + Coming(n.Name) + memory) / n.MaxMem)).Select(n => n.Name)];
    }

    /// <summary>May the service account add VMs to High Availability, and may it see the load of the hosts?</summary>
    public async Task<(bool Ha, bool Load)> RightsAsync(CancellationToken ct)
    {
        async Task<bool> Has(string path, string right) =>
            (await pve.GetAsync("access/permissions?path=" + Uri.EscapeDataString(path), ct))?[path]?[right] is not null; // the value only says whether it propagates
        return (await Has("/", "Sys.Console"), (await vms.InventoryAsync(ct)).Online.All(n => n.MaxMem > 0));
    }

    void CheckMayCreate(PortalUser user)
    {
        if (user.IsAdmin) return;
        var (allowed, created) = store.CreateState(user.Oid);
        if (!allowed) throw new PortalException(403, "Je mag geen VM's aanmaken. Vraag een beheerder om dit aan te zetten.");
        if (created >= store.Limits.MaxNewPerMonth) throw new PortalException(403, $"Je hebt deze maand al {created} VM's aangemaakt. Een beheerder kan dit voor je resetten.");
    }

    VmPolicy ReadyPolicy() => store.Policy is { Ready: true } p ? p : throw new PortalException(409, "Een beheerder moet eerst de vaste waarden voor nieuwe VM's invullen op de pagina Limieten.");

    public async Task<CreateChoices> CreateChoicesAsync(PortalUser user, CancellationToken ct)
    {
        CheckMayCreate(user);
        var p = ReadyPolicy();
        var c = await ChoicesAsync((await PlacementAsync(0, ct))[0], ct);
        var limits = user.IsAdmin ? null : store.Limits;
        return new(p.IsoStorage!, p.DiskStorage!, p.Bridge!, p.Vlans!, p.VlanNames ?? [], [.. c.Isos.Where(i => i.Id.StartsWith(p.IsoStorage + ":", StringComparison.Ordinal))], CpuTypes,
            limits, limits?.MaxNewPerMonth - store.CreateState(user.Oid).Created);
    }

    /// <summary>All storage, networks and ISO storage in the cluster, for the page where an administrator picks the fixed values.</summary>
    public async Task<HardwareChoices> ClusterChoicesAsync(CancellationToken ct) => await ChoicesAsync((await PlacementAsync(0, ct))[0], ct);

    public async Task<PortalTask> CreateAsync(PortalUser user, CreateRequest r, CancellationToken ct)
    {
        CheckMayCreate(user);
        var p = ReadyPolicy();
        CheckName(r.Name);
        Pick(r.OsType, CreateOs, "besturingssysteem");
        var windows = r.OsType.StartsWith("win", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(r.Iso)) throw PortalException.Bad("Kies een ISO-bestand.");
        if (windows && string.IsNullOrEmpty(r.VirtioIso)) throw PortalException.Bad("Kies ook een ISO-bestand met de VirtIO-drivers.");
        if (!string.IsNullOrEmpty(r.Display)) Pick(r.Display, Displays, "beeldscherm");
        Pick(r.Machine, Machines, "machinetype"); Pick(r.Bios, ["seabios", "ovmf"], "firmware");
        Pick(r.CpuType, CpuTypes, "CPU-type");
        if (r.Efi && r.Bios != "ovmf") throw PortalException.Bad("Een EFI-schijf werkt alleen met UEFI.");
        Range(r.Sockets, 1, 4, "Aantal sockets"); Range(r.Cores, 1, 512, "Aantal cores"); Range(r.MemoryMb, 16, 4 * 1024 * 1024, "Geheugen (MB)");
        if (r.Disks is not { Length: > 0 and <= 31 }) throw PortalException.Bad("Een nieuwe VM heeft minimaal 1 en maximaal 31 schijven.");
        foreach (var d in r.Disks) { Range(d.SizeGb, 1, 128 * 1024, "Schijfgrootte (GB)"); Pick(d.Cache ?? DefaultCache, CacheModes, "cache"); }
        CheckLimit(user, r.Sockets * r.Cores, l => l.MaxCores, "cores");
        CheckLimit(user, r.MemoryMb, l => l.MaxMemoryMb, "MB geheugen");
        CheckLimit(user, r.Disks.Sum(d => (long)d.SizeGb), l => l.MaxDiskGb, "GB schijfruimte");
        if (!p.Vlans!.Contains(r.Vlan)) throw new PortalException(403, "Dit VLAN mag je niet kiezen.");
        if (!(await RightsAsync(ct)).Ha) throw new PortalException(409, "De portal mag nog geen VM's aan High Availability toevoegen. Een beheerder ziet op de pagina Limieten welk recht ontbreekt.");

        await _createGate.WaitAsync(ct);
        try
        {
            var memory = r.MemoryMb * 1048576L;
            string? node = null;
            foreach (var n in await PlacementAsync(memory, ct))
            {
                var c = await ChoicesAsync(n, ct);
                bool Iso(string? id) => id is not null && id.StartsWith(p.IsoStorage + ":", StringComparison.Ordinal) && c.Isos.Any(i => i.Id == id);
                if (c.Storages.Any(s => s.Id == p.DiskStorage) && c.Bridges.Contains(p.Bridge!) && Iso(r.Iso) && (!windows || Iso(r.VirtioIso))) { node = n; break; }
            }
            if (node is null) throw PortalException.Bad("Deze combinatie van opslag, netwerk en ISO is nergens samen beschikbaar.");
            var id = await NewIdAsync(ct);
            var smbios = Guid.NewGuid().ToString();
            var form = new Dictionary<string, string>
            {
                ["vmid"] = id.ToString(), ["name"] = r.Name, ["ostype"] = r.OsType, ["sockets"] = r.Sockets.ToString(), ["cores"] = r.Cores.ToString(), ["cpu"] = r.CpuType,
                ["memory"] = r.MemoryMb.ToString(), ["scsihw"] = ScsiController, ["machine"] = r.Machine, ["bios"] = r.Bios, ["agent"] = "enabled=1", ["smbios1"] = "uuid=" + smbios,
                ["net0"] = await NetValueAsync(node, new("virtio", p.Bridge!, r.Vlan, true, false, null), null, null, ct),
                ["ide2"] = r.Iso + ",media=cdrom", ["boot"] = "order=scsi0;ide2;net0", ["ha-managed"] = "1",
            };
            if (windows) form["ide0"] = r.VirtioIso + ",media=cdrom";
            if (!string.IsNullOrEmpty(r.Display)) form["vga"] = r.Display;
            for (var i = 0; i < r.Disks.Length; i++)
            {
                var d = r.Disks[i];
                form["scsi" + i] = $"{p.DiskStorage}:{d.SizeGb},ssd=1" + (d.Discard ? ",discard=on" : "") + (d.IoThread ? ",iothread=1" : "")
                    + (d.Backup ? "" : ",backup=0") + CacheValue(d.Cache);
            }
            if (r.Efi) form["efidisk0"] = p.DiskStorage + ":1,efitype=4m,pre-enrolled-keys=1";
            if (r.Tpm) form["tpmstate0"] = p.DiskStorage + ":1,version=v2.0";
            if (r.Start) form["start"] = "1";

            var vm = new VmRecordRef(id, r.Name);
            store.StartCreate(user, id, smbios, r.Name);
            string? upid;
            try { upid = (await pve.PostAsync($"nodes/{node}/qemu", form, ct))?.ToString(); }
            catch (Exception ex) when (ex is ProxmoxException or PortalException { Status: 503 }) // refused, or no host was reached
            {
                store.UndoCreate(user, smbios);
                audit.Write(user, "VM aanmaken", vm, null, "geweigerd door platform");
                log.LogWarning("VM {Vmid} niet aangemaakt: {Error}", id, ex.Message);
                throw;
            }
            // When no answer came, the VM may exist after all. Its maker then keeps the right to it.
            Remember(id, node, memory);
            vms.Expect(id, r.Name, r.Sockets * r.Cores, memory);
            audit.Write(user, "VM aanmaken", vm, $"{r.Sockets}×{r.Cores} cores, {r.MemoryMb} MB, {r.Disks.Sum(d => (long)d.SizeGb)} GB, VLAN {r.Vlan}", "gestart");
            return tasks.Track(user, vm, node, "VM aanmaken", upid, () => EnsureHaAsync(user, vm, r.Start), () => store.UndoCreate(user, smbios));
        }
        finally { _createGate.Release(); }
    }

    /// <summary>Proxmox only warns when adding to High Availability fails, so look whether it really happened and try once more.</summary>
    async Task<string?> EnsureHaAsync(PortalUser user, VmRecordRef vm, bool started)
    {
        try
        {
            vms.Invalidate();
            if ((await vms.InventoryAsync(default)).Vms.FirstOrDefault(v => v.Vmid == vm.Vmid) is { HighAvailability: true }) return null;
            await pve.PostAsync("cluster/ha/resources", new() { ["sid"] = "vm:" + vm.Vmid, ["state"] = started ? "started" : "stopped" }, default);
            return null;
        }
        catch (ProxmoxException ex) when (ex.Message.Contains("already defined", StringComparison.Ordinal)) { return null; }
        catch (Exception ex) when (ex is ProxmoxException or PortalException)
        {
            log.LogWarning("VM {Vmid} niet aan HA toegevoegd: {Error}", vm.Vmid, ex.Message);
            audit.Write(user, "Toevoegen aan HA", vm, null, "mislukt");
            return "gelukt, maar niet toegevoegd aan High Availability";
        }
    }

    public async Task<PortalTask> CloneAsync(PortalUser user, VmRecord vm, CloneRequest r, CancellationToken ct)
    {
        CheckName(r.Name);
        if (r.Linked && !vm.Template) throw PortalException.Bad("Een gekoppelde kloon kan alleen van een sjabloon.");
        await _createGate.WaitAsync(ct);
        try
        {
            var id = await NewIdAsync(ct);
            var form = new Dictionary<string, string> { ["newid"] = id.ToString(), ["name"] = r.Name, ["full"] = r.Linked ? "0" : "1" };
            if (!r.Linked && !string.IsNullOrEmpty(r.Storage)) form["storage"] = await StorageAsync(user, vm.Node, r.Storage, ct);
            var upid = (await pve.PostAsync($"{vm.Path}/clone", form, ct))?.ToString();
            Remember(id);
            vms.Expect(id, r.Name, vm.Cores, vm.MaxMem);
            audit.Write(user, "VM klonen", vm.Ref, $"naar {id} {r.Name}", "gestart");
            return tasks.Track(user, vm.Ref, vm.Node, "VM klonen", upid, () => EnsureHaAsync(user, new(id, r.Name), false));
        }
        finally { _createGate.Release(); }
    }

    public async Task<PortalTask> DeleteAsync(PortalUser user, VmRecord vm, string? confirmName, CancellationToken ct)
    {
        if (confirmName != vm.Name) throw PortalException.Bad("De ingevulde naam komt niet overeen met de naam van de VM.");
        if (vm.Status == "running") throw new PortalException(409, "Zet de VM eerst uit.");
        var upid = (await pve.DeleteAsync($"{vm.Path}?purge=1", ct))?.ToString();
        audit.Write(user, "VM verwijderen", vm.Ref, null, "gestart");
        return tasks.Track(user, vm.Ref, vm.Node, "VM verwijderen", upid, () => { store.RemoveGrantsFor(vm.Vmid); return Task.FromResult<string?>(null); });
    }
}
