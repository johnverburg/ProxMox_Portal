using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using VmPortal.Core;

namespace VmPortal.Proxmox;

public sealed record ConfigItem(string Key, string? Value, string? Pending, bool Delete);
public sealed record HardwareView(string Digest, List<ConfigItem> Items);
public sealed record StorageChoice(string Id, long Free, long Total);
public sealed record NamedChoice(string Id, string? Text);
public sealed record HardwareChoices(List<StorageChoice> Storages, List<NamedChoice> Isos, List<string> Bridges, List<NamedChoice> Pci, List<NamedChoice> Usb);

public sealed record CpuRequest(int Sockets, int Cores, string? Type, string? Digest);
public sealed record MemoryRequest(int MemoryMb, int? MinimumMb, string? Digest);
public sealed record AddDiskRequest(string Bus, string Storage, int SizeGb, bool Discard, bool Ssd, string? Digest);
public sealed record EditDiskRequest(int AddGb, bool? Discard, bool? Ssd, bool? Backup, string? Cache, string? Digest);
public sealed record AttachDiskRequest(string Unused, string Bus, string? Digest);
public sealed record NetRequest(string Model, string Bridge, int? Vlan, bool Firewall, bool Disconnected, string? Digest);
public sealed record CdRequest(string? Iso, string? Digest);
public sealed record DeviceRequest(string Type, string? Id, string? Storage, string? Digest);
public sealed record OptionsRequest(string? Name, string? Description, bool? OnBoot, bool? Agent, string? Display, string? OsType,
    string? Bios, string? Machine, string? ScsiController, string[]? BootOrder, string? Digest);
public sealed record CreateRequest(string Name, int? Vmid, string OsType, int Sockets, int Cores, int MemoryMb, string Storage, int DiskGb,
    string Bridge, int? Vlan, string? Iso, bool Uefi, bool Tpm, bool Start);
public sealed record CloneRequest(string Name, int? Vmid, string? Storage, bool Linked);

/// <summary>
/// Builds every Proxmox configuration value itself from typed input. Raw configuration text from the browser is never
/// passed on: with it, somebody could attach another VM's disk to their own VM.
/// </summary>
public sealed partial class HardwareService(ProxmoxClient pve, VmService vms, TaskTracker tasks, Store store, AuditLog audit)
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
    static readonly string[] CacheModes = ["none", "writeback", "writethrough", "directsync", "unsafe"];
    static readonly string[] NetModels = ["virtio", "e1000", "e1000e", "rtl8139", "vmxnet3"];
    static readonly string[] Displays = ["std", "virtio", "virtio-gl", "qxl", "vmware", "cirrus", "serial0"];
    static readonly string[] OsTypes = ["l26", "win11", "win10", "win8", "other"];
    static readonly string[] Machines = ["q35", "pc"];
    static readonly string[] ScsiTypes = ["virtio-scsi-single", "virtio-scsi-pci", "lsi", "lsi53c810", "megasas", "pvscsi"];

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
        return new(config.Str("digest") ?? "", [.. items.Where(i => IsShown(i.Key))]);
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
            [.. isos.OrderBy(i => i.Text, StringComparer.OrdinalIgnoreCase)], bridges, await Mapping("pci"), await Mapping("usb"));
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

    async Task<string> StorageAsync(string node, string? id, CancellationToken ct) =>
        (await ChoicesAsync(node, ct)).Storages.Any(s => s.Id == id) ? id! : throw PortalException.Bad("Deze opslag is niet beschikbaar.");

    public Task<PortalTask> AddDiskAsync(PortalUser user, VmRecord vm, AddDiskRequest r, CancellationToken ct)
    {
        Range(r.SizeGb, 1, 128 * 1024, "Schijfgrootte (GB)");
        Pick(r.Bus, [.. BusSize.Keys], "bus");
        return ApplyAsync(user, vm, "Schijf toevoegen", $"{r.SizeGb} GB op {r.Storage}", r.Digest, async (cur, items) =>
        {
            CheckLimit(user, (long)Math.Ceiling(TotalDisk(cur)) + r.SizeGb, l => l.MaxDiskGb, "GB schijfruimte");
            var value = $"{await StorageAsync(vm.Node, r.Storage, ct)}:{r.SizeGb}";
            if (r.Discard) value += ",discard=on";
            if (r.Ssd && r.Bus != "virtio") value += ",ssd=1";
            if (r.Bus == "virtio" || r.Bus == "scsi" && cur.GetValueOrDefault("scsihw") == "virtio-scsi-single") value += ",iothread=1";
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
            if (r.Cache is { } cache) Set("cache", Pick(cache, CacheModes, "cache") == "none" ? null : cache);
            return Form((key, string.Join(',', parts)));
        }, ct);
    }

    public Task<PortalTask> AttachDiskAsync(PortalUser user, VmRecord vm, AttachDiskRequest r, CancellationToken ct)
    {
        Pick(r.Bus, [.. BusSize.Keys], "bus");
        return ApplyAsync(user, vm, "Schijf koppelen", r.Unused, r.Digest, (cur, items) =>
            // The volume name comes from this VM's own configuration, never from the browser.
            r.Unused is not null && r.Unused.StartsWith("unused", StringComparison.Ordinal) && cur.TryGetValue(r.Unused, out var volume)
                ? Form((Free(r.Bus, BusSize[r.Bus], items), volume.Split(',')[0]))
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
            async (_, items) => new() { [Free("net", 32, items)] = await NetValueAsync(vm.Node, r, null, null, ct) }, ct);

    public Task<PortalTask> EditNetAsync(PortalUser user, VmRecord vm, string key, NetRequest r, CancellationToken ct)
    {
        if (!NetKey().IsMatch(key)) throw PortalException.Bad("Onbekende netwerkkaart.");
        return ApplyAsync(user, vm, "Netwerkkaart wijzigen", $"{key} {r.Bridge} VLAN {r.Vlan?.ToString() ?? "-"}", r.Digest, async (cur, _) =>
        {
            if (!cur.TryGetValue(key, out var value)) throw PortalException.Bad("Onbekende netwerkkaart.");
            var parts = value.Split(',');
            var mac = parts.Select(p => p.Split('=')).FirstOrDefault(p => p.Length == 2 && NetModels.Contains(p[0]))?[1];
            var keep = parts.Where(p => p.StartsWith("mtu=", StringComparison.Ordinal) || p.StartsWith("queues=", StringComparison.Ordinal)
                || p.StartsWith("rate=", StringComparison.Ordinal) || p.StartsWith("trunks=", StringComparison.Ordinal));
            return new() { [key] = await NetValueAsync(vm.Node, r, mac, keep, ct) };
        }, ct);
    }

    async Task<string> CdValueAsync(string node, string? iso, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(iso)) return "none,media=cdrom";
        return (await ChoicesAsync(node, ct)).Isos.Any(i => i.Id == iso) ? iso + ",media=cdrom" : throw PortalException.Bad("Dit ISO-bestand is niet beschikbaar.");
    }

    public Task<PortalTask> SetCdAsync(PortalUser user, VmRecord vm, string key, CdRequest r, CancellationToken ct)
    {
        if (!DriveKey().IsMatch(key)) throw PortalException.Bad("Onbekend cd-station.");
        return ApplyAsync(user, vm, "Cd wisselen", string.IsNullOrEmpty(r.Iso) ? "leeg" : r.Iso, r.Digest, async (cur, _) =>
            cur.TryGetValue(key, out var value) && IsCdrom(value)
                ? new() { [key] = await CdValueAsync(vm.Node, r.Iso, ct) }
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
                    return new() { [q35 ? Free("sata", 6, items) : Free("ide", 4, items)] = await CdValueAsync(vm.Node, r.Id, ct) };
                case "pci" or "usb":
                    var choices = await ChoicesAsync(vm.Node, ct);
                    if ((r.Type == "pci" ? choices.Pci : choices.Usb).All(c => c.Id != r.Id)) throw PortalException.Bad("Dit apparaat is niet beschikbaar.");
                    if (r.Type == "usb") return new() { [Free("usb", 5, items)] = "mapping=" + r.Id };
                    return new() { [Free("hostpci", 16, items)] = "mapping=" + r.Id + ((cur.GetValueOrDefault("machine") ?? "").Contains("q35") ? ",pcie=1" : "") };
                case "serial": return new() { [Free("serial", 4, items)] = "socket" };
                case "rng": Single("rng0"); return new() { ["rng0"] = "source=/dev/urandom" };
                case "efi": Single("efidisk0"); return new() { ["efidisk0"] = await StorageAsync(vm.Node, r.Storage, ct) + ":1,efitype=4m,pre-enrolled-keys=1" };
                case "tpm": Single("tpmstate0"); return new() { ["tpmstate0"] = await StorageAsync(vm.Node, r.Storage, ct) + ":1,version=v2.0" };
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
            if (r.ScsiController is not null) form["scsihw"] = Pick(r.ScsiController, ScsiTypes, "SCSI-controller");
            if (r.BootOrder is not null)
            {
                if (r.BootOrder.Any(k => !cur.ContainsKey(k) || !(DriveKey().IsMatch(k) || NetKey().IsMatch(k))) || r.BootOrder.Distinct().Count() != r.BootOrder.Length)
                    throw PortalException.Bad("Ongeldige opstartvolgorde.");
                form["boot"] = "order=" + string.Join(';', r.BootOrder);
            }
            return form.Count > 0 ? Task.FromResult(form) : throw PortalException.Bad("Er is niets gewijzigd.");
        }, ct);

    static IEnumerable<string> Changed(OptionsRequest r) => typeof(OptionsRequest).GetProperties()
        .Where(p => p.Name != nameof(r.Digest) && p.GetValue(r) is not null).Select(p => p.Name);

    static string CheckName(string? name) => name is not null && VmName().IsMatch(name) ? name
        : throw PortalException.Bad("Gebruik voor de naam alleen letters, cijfers, streepjes en punten (maximaal 63 tekens).");

    // ---------- admin only: create, clone, delete ----------

    async Task<int> NewIdAsync(int? wanted, CancellationToken ct)
    {
        if (wanted is { } id)
        {
            Range(id, 100, 999999999, "VM-nummer");
            return (await vms.InventoryAsync(ct)).Vms.Any(v => v.Vmid == id) ? throw PortalException.Bad("Dit VM-nummer is al in gebruik.") : id;
        }
        return int.Parse((await pve.GetAsync("cluster/nextid", ct))!.ToString());
    }

    /// <summary>Hosts are not shown, so the portal places a new VM itself: on the online host with the least memory handed out.</summary>
    async Task<string[]> PlacementAsync(CancellationToken ct)
    {
        var inv = await vms.InventoryAsync(ct);
        return inv.OnlineNodes.Length > 0 ? [.. inv.OnlineNodes.OrderBy(n => inv.Vms.Where(v => v.Node == n && v.Status == "running").Sum(v => v.MaxMem))]
            : throw new PortalException(503, "Er is geen plek om een VM te plaatsen.");
    }

    public async Task<HardwareChoices> CreateChoicesAsync(CancellationToken ct) => await ChoicesAsync((await PlacementAsync(ct))[0], ct);

    public async Task<PortalTask> CreateAsync(PortalUser user, CreateRequest r, CancellationToken ct)
    {
        CheckName(r.Name);
        Range(r.Sockets, 1, 4, "Aantal sockets"); Range(r.Cores, 1, 512, "Aantal cores");
        Range(r.MemoryMb, 16, 4 * 1024 * 1024, "Geheugen (MB)"); Range(r.DiskGb, 1, 128 * 1024, "Schijfgrootte (GB)");
        Pick(r.OsType, OsTypes, "besturingssysteem");
        string? node = null;
        foreach (var n in await PlacementAsync(ct))
        {
            var c = await ChoicesAsync(n, ct);
            if (c.Storages.Any(s => s.Id == r.Storage) && c.Bridges.Contains(r.Bridge) && (string.IsNullOrEmpty(r.Iso) || c.Isos.Any(i => i.Id == r.Iso))) { node = n; break; }
        }
        if (node is null) throw PortalException.Bad("Deze combinatie van opslag, netwerk en ISO is nergens samen beschikbaar.");
        var id = await NewIdAsync(r.Vmid, ct);
        var form = new Dictionary<string, string>
        {
            ["vmid"] = id.ToString(), ["name"] = r.Name, ["ostype"] = r.OsType, ["sockets"] = r.Sockets.ToString(), ["cores"] = r.Cores.ToString(),
            ["cpu"] = "x86-64-v2-AES", ["memory"] = r.MemoryMb.ToString(), ["scsihw"] = "virtio-scsi-single", ["machine"] = r.Uefi || r.Tpm ? "q35" : "pc", ["agent"] = "enabled=1",
            ["scsi0"] = $"{r.Storage}:{r.DiskGb},discard=on,iothread=1",
            ["net0"] = await NetValueAsync(node, new("virtio", r.Bridge, r.Vlan, true, false, null), null, null, ct),
            ["ide2"] = await CdValueAsync(node, r.Iso, ct), ["boot"] = "order=scsi0;ide2;net0",
        };
        if (r.Uefi) { form["bios"] = "ovmf"; form["efidisk0"] = r.Storage + ":1,efitype=4m,pre-enrolled-keys=1"; }
        if (r.Tpm) form["tpmstate0"] = r.Storage + ":1,version=v2.0";
        if (r.Start) form["start"] = "1";
        var vm = new VmRecordRef(id, r.Name);
        var upid = (await pve.PostAsync($"nodes/{node}/qemu", form, ct))?.ToString();
        audit.Write(user, "VM aanmaken", vm, $"{r.Sockets}×{r.Cores} cores, {r.MemoryMb} MB, {r.DiskGb} GB", "gestart");
        return tasks.Track(user, vm, node, "VM aanmaken", upid);
    }

    public async Task<PortalTask> CloneAsync(PortalUser user, VmRecord vm, CloneRequest r, CancellationToken ct)
    {
        CheckName(r.Name);
        if (r.Linked && !vm.Template) throw PortalException.Bad("Een gekoppelde kloon kan alleen van een sjabloon.");
        var id = await NewIdAsync(r.Vmid, ct);
        var form = new Dictionary<string, string> { ["newid"] = id.ToString(), ["name"] = r.Name, ["full"] = r.Linked ? "0" : "1" };
        if (!r.Linked && !string.IsNullOrEmpty(r.Storage)) form["storage"] = await StorageAsync(vm.Node, r.Storage, ct);
        var upid = (await pve.PostAsync($"{vm.Path}/clone", form, ct))?.ToString();
        audit.Write(user, "VM klonen", vm.Ref, $"naar {id} {r.Name}", "gestart");
        return tasks.Track(user, vm.Ref, vm.Node, "VM klonen", upid);
    }

    public async Task<PortalTask> DeleteAsync(PortalUser user, VmRecord vm, string? confirmName, CancellationToken ct)
    {
        if (confirmName != vm.Name) throw PortalException.Bad("De ingevulde naam komt niet overeen met de naam van de VM.");
        if (vm.Status == "running") throw new PortalException(409, "Zet de VM eerst uit.");
        var upid = (await pve.DeleteAsync($"{vm.Path}?purge=1", ct))?.ToString();
        audit.Write(user, "VM verwijderen", vm.Ref, null, "gestart");
        return tasks.Track(user, vm.Ref, vm.Node, "VM verwijderen", upid, () => store.RemoveGrantsFor(vm.Vmid));
    }
}
