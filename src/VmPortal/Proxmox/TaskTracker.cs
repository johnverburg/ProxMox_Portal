using System.Collections.Concurrent;
using VmPortal.Core;

namespace VmPortal.Proxmox;

public sealed class PortalTask
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required int Vmid { get; init; }
    public required string VmName { get; init; }
    public DateTimeOffset Started { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? Finished { get; set; }
    public string State { get; set; } = "running"; // running | ok | failed
    public string? Message { get; set; }
    internal string Oid { get; init; } = "";
}

/// <summary>Follows Proxmox tasks on the server. The browser only sees an own ID, because a Proxmox task ID contains the host name.</summary>
public sealed class TaskTracker(ProxmoxClient pve, VmService vms, HostNameFilter filter, AuditLog audit, IHostApplicationLifetime life, ILogger<TaskTracker> log)
{
    readonly ConcurrentDictionary<string, PortalTask> _tasks = new();

    public bool IsBusy(int vmid) => _tasks.Values.Any(t => t.Vmid == vmid && t.State == "running");
    public IEnumerable<PortalTask> For(PortalUser user) => _tasks.Values.Where(t => t.Oid == user.Oid).OrderByDescending(t => t.Started).Take(30);

    public PortalTask Track(PortalUser user, VmRecordRef vm, string node, string title, string? upid,
        Func<Task<string?>>? onSuccess = null, Action? onFailure = null)
    {
        foreach (var old in _tasks.Values.Where(t => t.Finished < DateTimeOffset.UtcNow.AddHours(-2))) _tasks.TryRemove(old.Id, out _);
        var task = new PortalTask { Id = Guid.NewGuid().ToString("N"), Title = title, Vmid = vm.Vmid, VmName = vm.Name, Oid = user.Oid };
        _tasks[task.Id] = task;
        vms.Invalidate();
        if (upid is null || !upid.StartsWith("UPID:", StringComparison.Ordinal)) _ = FinishAsync(task, user, "OK", onSuccess, onFailure);
        else _ = FollowAsync(task, user, node, upid, onSuccess, onFailure);
        return task;
    }

    async Task FollowAsync(PortalTask task, PortalUser user, string node, string upid, Func<Task<string?>>? onSuccess, Action? onFailure)
    {
        var stop = life.ApplicationStopping;
        var failures = 0;
        try
        {
            while (true)
            {
                await Task.Delay(failures > 0 ? 5000 : 1000, stop);
                try
                {
                    var s = await pve.GetAsync($"nodes/{node}/tasks/{Uri.EscapeDataString(upid)}/status", stop);
                    failures = 0;
                    if (s.Str("status") == "running") continue;
                    await FinishAsync(task, user, s.Str("exitstatus") ?? "onbekend", onSuccess, onFailure);
                    return;
                }
                catch (Exception ex) when (ex is ProxmoxException or PortalException && ++failures < 60) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            log.LogError(ex, "Taak kon niet worden gevolgd");
            await FinishAsync(task, user, "De uitkomst van deze taak is onbekend. Controleer de VM.", null, null);
        }
    }

    /// <summary>onSuccess may return a remark for the user. A failed task whose outcome is unknown runs neither.</summary>
    async Task FinishAsync(PortalTask task, PortalUser user, string exit, Func<Task<string?>>? onSuccess, Action? onFailure)
    {
        var ok = exit == "OK" || exit.StartsWith("WARNINGS", StringComparison.Ordinal);
        string? remark = null;
        try { if (!ok) onFailure?.Invoke(); else if (onSuccess is not null) remark = await onSuccess(); }
        catch (Exception ex) { log.LogError(ex, "Nabewerking van taak mislukt"); }
        task.Message = remark ?? (exit == "OK" ? null : filter.Clean(exit));
        task.Finished = DateTimeOffset.UtcNow;
        task.State = ok ? "ok" : "failed";
        vms.Invalidate();
        audit.Write(user, task.Title, new(task.Vmid, task.VmName), "afgerond", ok ? remark ?? "gelukt" : "mislukt: " + task.Message);
    }
}
