using ACopy.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ACopy.Api.Services;

/// <summary>
/// Notices what no failed run reports: databases without a recent successful backup, and a backup disk too full for
/// the next one. Each problem is announced once, until it is solved and comes back.
/// </summary>
public class HealthMonitor(
    IServiceScopeFactory scopes, BackupRunner runner, SettingsStore settings, Notifier notifier,
    IOptions<PathsOptions> paths, IOptions<BackupOptions> options, ILogger<HealthMonitor> log) : BackgroundService
{
    private const string KeyOverdue = "alert.overdue"; // comma-separated target ids already announced
    private const string KeyDisk = "alert.disk";

    /// <summary>
    /// Overdue: the first scheduled backup after <paramref name="since"/> (the last good one, or the last change of the
    /// configuration) should have finished by now, even using its whole timeout plus an hour in the queue.
    /// </summary>
    public static bool IsOverdue(BackupTarget t, DateTimeOffset? lastSuccess, DateTimeOffset now, TimeZoneInfo tz)
    {
        if (!t.Enabled || t.Orphaned) return false;
        var since = lastSuccess is { } ok && ok > t.UpdatedAt ? ok : t.UpdatedAt;
        return Scheduler.NextOccurrence(t.Schedule, since, tz) is { } due && now > due.AddMinutes(t.TimeoutMinutes + 60);
    }

    /// <summary>Room the next backup needs: a new file is complete before an old one is deleted.</summary>
    public static long SpaceNeeded(long lastSize) => (long)(lastSize * 1.2) + 100L * 1024 * 1024;

    public static long? FreeSpace(string path)
    {
        try { return new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The largest backup that no longer fits, or null when all do.</summary>
    public static (string Name, long Needed, long Free)? DiskProblem(IEnumerable<(string Name, long? LastSize)> targets, long? free)
    {
        if (free is not { } f) return null;
        var worst = targets.Where(t => t.LastSize != null).OrderByDescending(t => t.LastSize).FirstOrDefault();
        return worst.LastSize is { } size && SpaceNeeded(size) > f ? (worst.Name, SpaceNeeded(size), f) : null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // After a restart, missed backups are caught up first
        try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, options.Value.CatchUpDelaySeconds) + 60), stoppingToken); }
        catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try { await CheckAsync(); }
            catch (Exception e) { log.LogError(e, "Health check failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckAsync()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var targets = await db.Targets.AsNoTracking().Where(t => t.Enabled && !t.Orphaned).ToListAsync();
        var good = await LastGoodAsync(db);
        var tz = await settings.GetTimeZoneAsync();
        var now = DateTimeOffset.UtcNow;

        var overdue = targets.Where(t => !runner.IsActive(t.Id) && IsOverdue(t, good.TryGetValue(t.Id, out var g) ? g.At : null, now, tz)).ToList();
        var announced = (await settings.GetAsync(KeyOverdue) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        foreach (var t in overdue.Where(t => !announced.Contains(t.Id.ToString())))
        {
            var last = good.TryGetValue(t.Id, out var g) ? $"the last successful backup is from {TimeZoneInfo.ConvertTime(g.At, tz):yyyy-MM-dd HH:mm}" : "it has no successful backup yet";
            log.LogWarning("{Name} is overdue: {Last}", t.Name, last);
            await notifier.AlertAsync("backup.overdue", t.Name, $"backup overdue — {last}");
        }
        // Still running and overdue: neither announce nor forget
        var keep = overdue.Select(t => t.Id.ToString()).Concat(announced.Where(id => int.TryParse(id, out var i) && runner.IsActive(i)));
        await SetIfChangedAsync(KeyOverdue, string.Join(',', keep.Distinct().Order()));

        var disk = DiskProblem(targets.Select(t => (t.Name, good.TryGetValue(t.Id, out var g) ? g.Size : null)), FreeSpace(paths.Value.Backups));
        if (disk is { } d && await settings.GetAsync(KeyDisk) != "true")
        {
            log.LogWarning("Backup disk is nearly full: {Free} free, the next backup of {Name} needs about {Needed}", Notifier.FormatSize(d.Free), d.Name, Notifier.FormatSize(d.Needed));
            await notifier.AlertAsync("disk.low", "Backup disk", $"only {Notifier.FormatSize(d.Free)} free — the next backup of {d.Name} needs about {Notifier.FormatSize(d.Needed)}");
        }
        await SetIfChangedAsync(KeyDisk, disk == null ? "" : "true");
    }

    private async Task SetIfChangedAsync(string key, string value)
    {
        if ((await settings.GetAsync(key) ?? "") != value) await settings.SetAsync(key, value);
    }

    /// <summary>Per target: start and size of its newest successful backup.</summary>
    public static async Task<Dictionary<int, (DateTimeOffset At, long? Size)>> LastGoodAsync(AppDbContext db)
    {
        var ids = await db.Runs.Where(r => r.Status == RunStatus.Succeeded && r.Kind == RunKind.Backup)
            .GroupBy(r => r.TargetId).Select(g => g.Max(r => r.Id)).ToListAsync();
        return (await db.Runs.Where(r => ids.Contains(r.Id)).Select(r => new { r.TargetId, r.StartedAt, r.SizeBytes }).ToListAsync())
            .ToDictionary(r => r.TargetId, r => (r.StartedAt, r.SizeBytes));
    }
}
