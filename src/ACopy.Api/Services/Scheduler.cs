using ACopy.Api.Data;
using Cronos;
using Microsoft.EntityFrameworkCore;

namespace ACopy.Api.Services;

/// <summary>
/// Fires scheduled backups. A backup missed because ACopy was down runs once, a little after start-up (unless
/// turned off in Settings). One that had started and was cut short is not repeated: if it was the backup that brought
/// the host down, doing it again right after the reboot would do so again.
/// </summary>
public class Scheduler(
    IServiceScopeFactory scopes, BackupRunner runner, SettingsStore settings, Microsoft.Extensions.Options.IOptions<BackupOptions> options, ILogger<Scheduler> log) : BackgroundService
{
    private readonly Dictionary<int, (string Schedule, string Tz, DateTimeOffset? Due)> _due = [];

    public static CronExpression? TryParse(string? schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule)) return null;
        var fields = schedule.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        try { return CronExpression.Parse(schedule.Trim(), fields == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard); }
        catch (CronFormatException) { return null; }
    }

    public static DateTimeOffset? NextOccurrence(string schedule, DateTimeOffset from, TimeZoneInfo tz) =>
        TryParse(schedule)?.GetNextOccurrence(from, tz);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        var startedAt = DateTimeOffset.UtcNow;
        var caughtUp = false;
        do
        {
            if (!caughtUp && DateTimeOffset.UtcNow - startedAt >= TimeSpan.FromSeconds(options.Value.CatchUpDelaySeconds))
            {
                caughtUp = true;
                try { await CatchUpAsync(startedAt); }
                catch (Exception e) { log.LogError(e, "Catching up missed backups failed"); }
            }
            try { await TickAsync(); }
            catch (Exception e) { log.LogError(e, "Scheduler tick failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// The first occurrence that should have run between <paramref name="since"/> (the last run of any outcome, or the
    /// last configuration change) and <paramref name="startedAt"/> (when ACopy started), or null.
    /// </summary>
    public static DateTimeOffset? Missed(string schedule, DateTimeOffset since, DateTimeOffset startedAt, TimeZoneInfo tz) =>
        NextOccurrence(schedule, since, tz) is { } due && due <= startedAt ? due : null;

    private async Task CatchUpAsync(DateTimeOffset startedAt)
    {
        if (await settings.GetAsync(SettingsStore.KeyCatchUpMissed) == "false") return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tz = await settings.GetTimeZoneAsync();
        var targets = await db.Targets.AsNoTracking().Where(t => t.Enabled && !t.Orphaned).OrderBy(t => t.Id).ToListAsync();
        var lastIds = await db.Runs.Where(r => r.Kind == RunKind.Backup).GroupBy(r => r.TargetId).Select(g => g.Max(r => r.Id)).ToListAsync();
        var lastRuns = await db.Runs.AsNoTracking().Where(r => lastIds.Contains(r.Id)).ToDictionaryAsync(r => r.TargetId, r => r.StartedAt);
        foreach (var t in targets)
        {
            var since = lastRuns.TryGetValue(t.Id, out var last) && last > t.UpdatedAt ? last : t.UpdatedAt;
            if (Missed(t.Schedule, since, startedAt, tz) is not { } due || runner.IsActive(t.Id)) continue;
            log.LogInformation("Catching up the backup of {Name} missed at {Due:u}", t.Name, due);
            await runner.StartAsync(t.Id, RunTrigger.Schedule);
        }
    }

    private async Task TickAsync()
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var targets = await db.Targets.AsNoTracking()
            .Where(t => t.Enabled && !t.Orphaned)
            .Select(t => new { t.Id, t.Schedule, t.Name })
            .ToListAsync();
        var tzId = await settings.GetTimeZoneIdAsync();
        var tz = await settings.GetTimeZoneAsync();
        var now = DateTimeOffset.UtcNow;

        foreach (var id in _due.Keys.Except(targets.Select(t => t.Id)).ToList()) _due.Remove(id);

        foreach (var t in targets)
        {
            if (!_due.TryGetValue(t.Id, out var entry) || entry.Schedule != t.Schedule || entry.Tz != tzId)
            {
                _due[t.Id] = (t.Schedule, tzId, NextOccurrence(t.Schedule, now, tz));
                continue;
            }
            if (entry.Due is not { } due || due > now) continue;

            _due[t.Id] = entry with { Due = NextOccurrence(t.Schedule, now, tz) };
            if (runner.IsActive(t.Id))
            {
                log.LogInformation("Skipping scheduled backup of {Name}: previous run still in progress", t.Name);
                continue;
            }
            log.LogInformation("Scheduled backup of {Name}", t.Name);
            await runner.StartAsync(t.Id, RunTrigger.Schedule);
        }
    }
}
