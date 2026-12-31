using System.Text.RegularExpressions;
using VmPortal.Core;
using VmPortal.Proxmox;

namespace VmPortal.Api;

public sealed record PowerRequest(string Action);
public sealed record SnapshotRequest(string Name, string? Description, bool IncludeMemory);
public sealed record DescriptionRequest(string? Description);
public sealed record DeleteVmRequest(string? Name);
public sealed record GrantRequest(int[] Vmids, int Version, string? Name, string? Upn);

public sealed record CreateRightRequest(bool Allowed);
public sealed record UpdateRequest(string? Version);

public static partial class Endpoints
{
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]{1,39}\z")] private static partial Regex SnapName();

    static readonly Dictionary<string, (string Path, string Title)> Power = new()
    {
        ["start"] = ("start", "Starten"), ["shutdown"] = ("shutdown", "Afsluiten"), ["reboot"] = ("reboot", "Herstarten"),
        ["stop"] = ("stop", "Geforceerd stoppen"), ["reset"] = ("reset", "Harde reset"),
        ["pause"] = ("suspend", "Pauzeren"), ["resume"] = ("resume", "Hervatten"),
    };

    static PortalUser Me(HttpContext c) => PortalUser.From(c.User) ?? throw new PortalException(403, "Je hebt geen toegang tot deze portal.");
    static string Snap(string name) => SnapName().IsMatch(name) && name is not "current" && !name.Equals("pending", StringComparison.OrdinalIgnoreCase) ? name
        : throw PortalException.Bad("Een snapshotnaam begint met een letter en bevat alleen letters, cijfers, - en _ (2 tot 40 tekens).");

    public static void MapPortalApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/me", (HttpContext c, Store store) => { var u = Me(c); return new { u.Name, u.Upn, u.IsAdmin, limits = u.IsAdmin ? new Limits() : store.Limits, canCreate = u.IsAdmin || store.CreateState(u.Oid).Allowed }; });
        api.MapGet("/tasks", (HttpContext c, TaskTracker t) => t.For(Me(c)));

        api.MapGet("/vms", async (HttpContext c, VmService vms, TaskTracker t, CancellationToken ct) => (await vms.ListAsync(Me(c), ct)).Select(v => Dto(v, t) is var d && vms.IsArriving(v) ? d with { Busy = true } : d));
        api.MapGet("/vms/{id:int}", async (int id, HttpContext c, VmService vms, TaskTracker t, ProxmoxClient pve, CancellationToken ct) =>
        {
            var vm = await vms.RequireAsync(Me(c), id, ct);
            var s = await pve.GetAsync($"{vm.Path}/status/current", ct);
            var state = s.Str("status") == "running" && s.Str("qmpstatus") is "paused" or "suspended" ? "paused" : s.Str("status") ?? vm.Status;
            return Dto(vm with { Status = state }, t);
        });

        api.MapPost("/vms/{id:int}/power", async (int id, PowerRequest r, HttpContext c, VmService vms, TaskTracker tasks, ProxmoxClient pve, AuditLog audit, CancellationToken ct) =>
        {
            var user = Me(c);
            var vm = await vms.RequireAsync(user, id, ct);
            if (r.Action is null || !Power.TryGetValue(r.Action, out var p)) throw PortalException.Bad("Onbekende actie.");
            var form = new Dictionary<string, string>();
            // Proxmox refuses this flag for VMs managed by High Availability.
            if (r.Action == "stop" && !vm.HighAvailability) form["overrule-shutdown"] = "1";
            var upid = (await pve.PostAsync($"{vm.Path}/status/{p.Path}", form, ct))?.ToString();
            audit.Write(user, p.Title, vm.Ref, null, "gestart");
            return tasks.Track(user, vm.Ref, vm.Node, p.Title, upid);
        });

        api.MapPost("/vms/{id:int}/console", async (int id, HttpContext c, VmService vms, ConsoleService console, CancellationToken ct) =>
        {
            var user = Me(c);
            return await console.PrepareAsync(user, await vms.RequireAsync(user, id, ct), ct);
        });

        // Whether somebody may create VMs is decided in HardwareService, for the choices as well as for the creation itself.
        api.MapGet("/create-choices", (HttpContext c, HardwareService h, CancellationToken ct) => h.CreateChoicesAsync(Me(c), ct));
        api.MapPost("/vms", (CreateRequest r, HttpContext c, HardwareService h) => h.CreateAsync(Me(c), r, c.RequestAborted));

        MapSnapshots(api);
        MapHardware(api);
        MapAdmin(api);
    }

    static VmDto Dto(VmRecord v, TaskTracker t) => new(v.Vmid, v.Name, v.Status, v.Cpu, v.Cores, v.Mem, v.MaxMem, v.Disk, v.Uptime, v.Tags, v.Lock, v.Template, t.IsBusy(v.Vmid));

    static void MapSnapshots(RouteGroupBuilder api)
    {
        var g = api.MapGroup("/vms/{id:int}/snapshots");
        g.MapGet("", async (int id, HttpContext c, VmService vms, ProxmoxClient pve, CancellationToken ct) =>
        {
            var vm = await vms.RequireAsync(Me(c), id, ct);
            return (await pve.GetAsync($"{vm.Path}/snapshot", ct)).Items().Select(s => new
            { name = s.Str("name"), description = s.Str("description"), time = s.Num("snaptime"), memory = s.Num("vmstate") == 1, parent = s.Str("parent"), current = s.Str("name") == "current" });
        });

        async Task<PortalTask> Run(HttpContext c, int id, string title, string detail, Func<ProxmoxClient, VmRecord, Task<System.Text.Json.Nodes.JsonNode?>> call)
        {
            var s = c.RequestServices;
            var user = Me(c);
            var vm = await s.GetRequiredService<VmService>().RequireAsync(user, id, c.RequestAborted);
            var upid = (await call(s.GetRequiredService<ProxmoxClient>(), vm))?.ToString();
            s.GetRequiredService<AuditLog>().Write(user, title, vm.Ref, detail, "gestart");
            return s.GetRequiredService<TaskTracker>().Track(user, vm.Ref, vm.Node, title, upid);
        }

        g.MapPost("", (int id, SnapshotRequest r, HttpContext c) =>
        {
            var name = Snap(r.Name ?? "");
            return Run(c, id, "Snapshot maken", name, (pve, vm) => pve.PostAsync($"{vm.Path}/snapshot",
                new() { ["snapname"] = name, ["description"] = r.Description ?? "", ["vmstate"] = r.IncludeMemory ? "1" : "0" }, c.RequestAborted));
        });
        g.MapPut("/{name}", (int id, string name, DescriptionRequest r, HttpContext c) => Run(c, id, "Snapshot bewerken", Snap(name), (pve, vm) =>
            pve.PutAsync($"{vm.Path}/snapshot/{name}/config", new() { ["description"] = r.Description ?? "" }, c.RequestAborted)));
        g.MapDelete("/{name}", (int id, string name, HttpContext c) => Run(c, id, "Snapshot verwijderen", Snap(name), (pve, vm) =>
            pve.DeleteAsync($"{vm.Path}/snapshot/{name}", c.RequestAborted)));
        g.MapPost("/{name}/rollback", (int id, string name, HttpContext c) => Run(c, id, "Snapshot terugzetten", Snap(name), (pve, vm) =>
            pve.PostAsync($"{vm.Path}/snapshot/{name}/rollback", [], c.RequestAborted)));
    }

    static void MapHardware(RouteGroupBuilder api)
    {
        var g = api.MapGroup("/vms/{id:int}/hardware");

        // Every handler below gets its VM from RequireAsync, so a VM without rights can never be reached.
        async Task<T> With<T>(HttpContext c, int id, Func<HardwareService, PortalUser, VmRecord, Task<T>> run)
        {
            var user = Me(c);
            var vm = await c.RequestServices.GetRequiredService<VmService>().RequireAsync(user, id, c.RequestAborted);
            return await run(c.RequestServices.GetRequiredService<HardwareService>(), user, vm);
        }

        g.MapGet("", (int id, HttpContext c) => With(c, id, (h, _, vm) => h.ViewAsync(vm, c.RequestAborted)));
        g.MapGet("/tags", (int id, HttpContext c) => With(c, id, (h, _, vm) => h.TagsAsync(vm, c.RequestAborted)));
        g.MapPut("/tags", (int id, TagsRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.SetTagsAsync(u, vm, r, c.RequestAborted)));
        g.MapGet("/choices", (int id, HttpContext c) => With(c, id, (h, u, vm) => h.ChoicesForAsync(u, vm.Node, c.RequestAborted)));
        g.MapPut("/cpu", (int id, CpuRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.CpuAsync(u, vm, r, c.RequestAborted)));
        g.MapPut("/memory", (int id, MemoryRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.MemoryAsync(u, vm, r, c.RequestAborted)));
        g.MapPut("/options", (int id, OptionsRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.OptionsAsync(u, vm, r, c.RequestAborted)));
        g.MapPost("/disks", (int id, AddDiskRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.AddDiskAsync(u, vm, r, c.RequestAborted)));
        g.MapPost("/disks/attach", (int id, AttachDiskRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.AttachDiskAsync(u, vm, r, c.RequestAborted)));
        g.MapPut("/disks/{key}", (int id, string key, EditDiskRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.EditDiskAsync(u, vm, key, r, c.RequestAborted)));
        g.MapPost("/nets", (int id, NetRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.AddNetAsync(u, vm, r, c.RequestAborted)));
        g.MapPut("/nets/{key}", (int id, string key, NetRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.EditNetAsync(u, vm, key, r, c.RequestAborted)));
        g.MapPut("/cd/{key}", (int id, string key, CdRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.SetCdAsync(u, vm, key, r, c.RequestAborted)));
        g.MapPost("/devices", (int id, DeviceRequest r, HttpContext c) => With(c, id, (h, u, vm) => h.AddDeviceAsync(u, vm, r, c.RequestAborted)));
        g.MapPost("/revert/{key}", (int id, string key, HttpContext c) => With(c, id, (h, u, vm) => h.RevertAsync(u, vm, key, c.RequestAborted)));
        g.MapDelete("/{key}", (int id, string key, string? digest, HttpContext c) => With(c, id, (h, u, vm) => h.RemoveAsync(u, vm, key, digest, c.RequestAborted)));
    }

    static void MapAdmin(RouteGroupBuilder api)
    {
        static async Task<VmRecord> Vm(HttpContext c, int id) => await c.RequestServices.GetRequiredService<VmService>().RequireAsync(Me(c), id, c.RequestAborted);

        var vm = api.MapGroup("/vms").RequireAuthorization(Roles.Admin);
        vm.MapPost("/{id:int}/clone", async (int id, CloneRequest r, HttpContext c, HardwareService h) => await h.CloneAsync(Me(c), await Vm(c, id), r, c.RequestAborted));
        vm.MapPost("/{id:int}/delete", async (int id, DeleteVmRequest r, HttpContext c, HardwareService h) => await h.DeleteAsync(Me(c), await Vm(c, id), r.Name, c.RequestAborted));

        var a = api.MapGroup("/admin").RequireAuthorization(Roles.Admin);
        a.MapGet("/policy", async (Store s, HardwareService h, CancellationToken ct) =>
        {
            var c = await h.ClusterChoicesAsync(ct);
            var (ha, load) = await h.RightsAsync(ct);
            return new { policy = s.Policy, isoStorages = c.IsoStorages, storages = c.Storages.Select(x => x.Id), c.Bridges, ha, load };
        });
        a.MapPut("/policy", async (VmPolicy r, HttpContext c, Store s, HardwareService h, AuditLog audit, CancellationToken ct) =>
        {
            var have = await h.ClusterChoicesAsync(ct);
            var vlans = (r.Vlans ?? []).Distinct().Order().ToArray();
            if (r.IsoStorage is null || !have.IsoStorages.Contains(r.IsoStorage) || have.Storages.All(x => x.Id != r.DiskStorage)) throw PortalException.Bad("Deze opslag is niet beschikbaar.");
            if (r.Bridge is null || !have.Bridges.Contains(r.Bridge)) throw PortalException.Bad("Dit netwerk is niet beschikbaar.");
            if (vlans.Length == 0 || vlans.Any(v => v is < 1 or > 4094)) throw PortalException.Bad("Vul minimaal één VLAN in, tussen 1 en 4094.");
            var names = (r.VlanNames ?? []).Where(n => vlans.Contains(n.Key) && !string.IsNullOrWhiteSpace(n.Value)).ToDictionary(n => n.Key, n => n.Value.Trim());
            if (names.Values.Any(n => n.Length > 40 || n.Any(char.IsControl))) throw PortalException.Bad("De naam van een VLAN mag maximaal 40 tekens lang zijn.");
            var next = r with { Vlans = vlans, VlanNames = names };
            s.Update(st => st.Policy = next);
            audit.Write(Me(c), "Vaste waarden wijzigen", null, $"{next.IsoStorage}, {next.DiskStorage}, {next.Bridge}, VLAN {string.Join(", ", vlans.Select(v => names.TryGetValue(v, out var n) ? $"{v} ({n})" : $"{v}"))}", "opgeslagen");
            return next;
        });
        a.MapGet("/audit", (AuditLog log, string? search, string[]? also) => log.Read(300, search, also ?? []));
        a.MapGet("/certificates", (CertificateService s, bool? refresh, CancellationToken ct) => s.GetAsync(refresh == true, ct));
        a.MapGet("/update", (UpdateService u, bool? refresh, CancellationToken ct) => u.GetAsync(refresh == true, ct));
        a.MapPost("/update", async (UpdateRequest r, HttpContext c, UpdateService u, CancellationToken ct) => { await u.StartAsync(Me(c), r.Version, ct); return new { started = true }; });
        a.MapGet("/limits", (Store s) => s.Limits);
        a.MapPut("/limits", (Limits r, HttpContext c, Store s, AuditLog audit) =>
        {
            if (r.MaxCores < 1 || r.MaxMemoryMb < 16 || r.MaxDiskGb < 1 || r.MaxNewPerMonth < 1) throw PortalException.Bad("Een limiet moet groter dan nul zijn. Laat het veld leeg voor onbeperkt.");
            s.Update(st => st.Limits = r);
            audit.Write(Me(c), "Limieten wijzigen", null, $"cores {r.MaxCores?.ToString() ?? "onbeperkt"}, MB {r.MaxMemoryMb?.ToString() ?? "onbeperkt"}, GB {r.MaxDiskGb?.ToString() ?? "onbeperkt"}, VM's per maand {r.MaxNewPerMonth?.ToString() ?? "onbeperkt"}", "opgeslagen");
            return r;
        });

        a.MapGet("/users", async (bool? refresh, Store store, EntraDirectory dir, EntraOptions entra, VmService vms, CancellationToken ct) =>
        {
            var members = await dir.MembersAsync(refresh == true, ct);
            var inv = (await vms.InventoryAsync(ct)).Vms;
            var stored = store.Read(s => s.Users.Values.ToDictionary(u => u.Oid, u => (u.Name, u.Upn, u.IsAdmin, u.LastLogin, u.Version, Grants: u.Grants.ToArray())));
            var ids = (members?.Select(m => m.Oid) ?? []).Union(stored.Where(s => members is null || s.Value.Grants.Length > 0).Select(s => s.Key));
            var users = ids.Select(oid =>
            {
                var m = members?.FirstOrDefault(x => x.Oid == oid);
                var known = stored.TryGetValue(oid, out var s);
                return new
                {
                    oid, name = m?.Name ?? s.Name, upn = m?.Upn ?? s.Upn, isAdmin = m?.IsAdmin ?? s.IsAdmin, lastLogin = s.LastLogin, version = s.Version, canCreate = store.CreateState(oid).Allowed, created = store.CreateState(oid).Created,
                    inGroup = members is null || m is not null,
                    vmids = known ? s.Grants.Where(g => inv.Any(v => VmService.Matches(g, v))).Select(g => g.Vmid).ToArray() : [],
                };
            }).OrderBy(u => u.name, StringComparer.OrdinalIgnoreCase);
            return new { users, maxNew = store.Limits.MaxNewPerMonth, source = members is not null ? "entra" : entra.ReadsGroups ? "error" : "logins" };
        });

        a.MapPut("/users/{oid}/vms", async (string oid, GrantRequest r, HttpContext c, Store store, VmService vms, EntraDirectory dir, AuditLog audit, CancellationToken ct) =>
        {
            var admin = Me(c);
            var member = (await dir.MembersAsync(false, ct))?.FirstOrDefault(m => m.Oid == oid);
            if (member is null && !store.Read(s => s.Users.ContainsKey(oid))) throw new PortalException(404, "Deze gebruiker is niet bekend.");
            vms.Invalidate(); // bind to the VM as it is right now
            var inv = (await vms.InventoryAsync(ct)).Vms.Where(v => !v.Template).ToDictionary(v => v.Vmid);
            var wanted = (r.Vmids ?? []).Distinct().ToArray();
            if (wanted.Any(id => !inv.ContainsKey(id))) throw PortalException.Bad("Een van de gekozen VM's bestaat niet meer. Vernieuw de lijst.");
            var have = store.GrantsOf(oid).Where(g => inv.TryGetValue(g.Vmid, out var v) && VmService.Matches(g, v)).ToDictionary(g => g.Vmid);
            var next = new List<Grant>();
            foreach (var id in wanted)
            {
                var v = inv[id];
                next.Add(have.TryGetValue(id, out var g) ? g
                    : new Grant(id, v.Uid, v.Uid is null ? await vms.SmbiosAsync(v, ct) : null, v.Name, admin.Upn, DateTimeOffset.UtcNow));
            }
            // A VM that is being created right now is not in the inventory yet; its maker keeps the right.
            next.AddRange(store.GrantsOf(oid).Where(g => g.Uid is null && g.SmbiosId is not null && g.GrantedAt > DateTimeOffset.UtcNow.AddHours(-1) && !inv.ContainsKey(g.Vmid)));
            var version = store.Update(s =>
            {
                if (!s.Users.TryGetValue(oid, out var u)) s.Users[oid] = u = new StoredUser { Oid = oid, Name = member!.Name, Upn = member.Upn, IsAdmin = member.IsAdmin };
                if (u.Version != r.Version) throw new PortalException(409, "Deze rechten zijn net gewijzigd. Vernieuw de lijst.");
                u.Grants = next;
                return ++u.Version;
            });
            var who = store.Read(s => s.Users[oid].Upn);
            foreach (var id in wanted.Except(have.Keys)) audit.Write(admin, "Recht toekennen", inv[id].Ref, who, "opgeslagen");
            foreach (var id in have.Keys.Except(wanted)) audit.Write(admin, "Recht intrekken", inv[id].Ref, who, "opgeslagen");
            return new { version };
        });

        async Task<string> Change(string oid, EntraDirectory dir, Store store, Action<StoredUser> change, CancellationToken ct)
        {
            var member = (await dir.MembersAsync(false, ct))?.FirstOrDefault(m => m.Oid == oid);
            return store.Update(s =>
            {
                if (!s.Users.TryGetValue(oid, out var u))
                    s.Users[oid] = u = member is null ? throw new PortalException(404, "Deze gebruiker is niet bekend.") : new StoredUser { Oid = oid, Name = member.Name, Upn = member.Upn, IsAdmin = member.IsAdmin };
                change(u);
                return u.Upn;
            });
        }
        a.MapPut("/users/{oid}/create", async (string oid, CreateRightRequest r, HttpContext c, Store store, EntraDirectory dir, AuditLog audit, CancellationToken ct) =>
        {
            var who = await Change(oid, dir, store, u => u.CanCreate = r.Allowed, ct);
            audit.Write(Me(c), r.Allowed ? "VM's aanmaken toestaan" : "VM's aanmaken intrekken", null, who, "opgeslagen");
            return new { r.Allowed };
        });
        a.MapPost("/users/{oid}/create-reset", async (string oid, HttpContext c, Store store, EntraDirectory dir, AuditLog audit, CancellationToken ct) =>
        {
            var who = await Change(oid, dir, store, u => u.CreateCount = 0, ct);
            audit.Write(Me(c), "Maandteller resetten", null, who, "opgeslagen");
            return new { created = 0 };
        });
    }
}
