using ACopy.Api;
using ACopy.Api.Data;
using ACopy.Api.Docker;
using ACopy.Api.Engines;
using ACopy.Api.Services;

namespace ACopy.Tests;

public class HostLoadTests
{
    private const long Gb = 1024L * 1024 * 1024;
    private const string MemInfo = "MemTotal:        2621440 kB\r\nMemFree:           99000 kB\r\nMemAvailable:     961536 kB\r\n";

    [Fact]
    public void Parse_ReadsMemoryAndFullPressure()
    {
        var s = HostLoad.Parse(MemInfo,
            "some avg10=5.00 avg60=3.64 avg300=2.18 total=1\nfull avg10=0.56 avg60=3.45 avg300=2.07 total=1\n",
            "some avg10=9.00 avg60=1.00 avg300=1.00 total=1\nfull avg10=84.58 avg60=6.91 avg300=3.35 total=1\n")!;
        Assert.Equal(2621440L * 1024, s.MemTotal);
        Assert.Equal(961536L * 1024, s.MemAvailable);
        Assert.Equal(0.56, s.MemoryPressure);
        Assert.Equal(84.58, s.DiskPressure);
    }

    [Fact]
    public void Parse_WithoutPsi_HasNoPressure()
    {
        var s = HostLoad.Parse(MemInfo, null, "")!;
        Assert.Null(s.MemoryPressure);
        Assert.Null(s.DiskPressure);
        Assert.Null(HostLoad.BusyReason(s, new BackupOptions()));
        Assert.Null(HostLoad.Parse("", null, null));
    }

    [Theory]
    [InlineData(100, 0, 0, "memory available")]
    [InlineData(2000, 30, 0, "memory pressure")]
    [InlineData(2000, 0, 95, "disk pressure")]
    [InlineData(2000, 10, 60, null)]
    public void BusyReason_ChecksEachLimit(long freeMb, double mem, double disk, string? expected)
    {
        var reason = HostLoad.BusyReason(new HostSample(4 * Gb, freeMb * 1024 * 1024, mem, disk), new BackupOptions());
        if (expected == null) Assert.Null(reason);
        else Assert.Contains(expected, reason);
    }

    [Fact]
    public void Resuming_NeedsHeadroom()
    {
        var s = new HostSample(4 * Gb, 2 * Gb, 0, 60);
        Assert.Null(HostLoad.BusyReason(s, new BackupOptions()));
        Assert.NotNull(HostLoad.BusyReason(s, new BackupOptions(), resuming: true));
    }

    [Fact]
    public void ZeroLimits_TurnTheChecksOff() =>
        Assert.Null(HostLoad.BusyReason(new HostSample(4 * Gb, 1, 100, 100), new BackupOptions { MinFreeMemoryPercent = 0, MaxMemoryPressure = 0, MaxDiskPressure = 0 }));
}

public class PacerTests
{
    private const int Mb = 1024 * 1024;
    private static readonly HostSample Calm = new(4000L * Mb, 2000L * Mb, 0, 0);
    private static readonly HostSample Busy = new(4000L * Mb, 50L * Mb, 0, 0);

    /// <summary>A pacer on a fake clock that only moves when the pacer waits.</summary>
    private sealed class Rig
    {
        public TimeSpan Now;
        public RunProgress Progress { get; } = new();
        public Pacer Pacer { get; }

        public Rig(long rate, Func<Rig, HostSample?> host, bool pause = true, BackupOptions? options = null) =>
            Pacer = new Pacer(rate, options ?? new BackupOptions(), pause, Progress, () => host(this), () => Now,
                (d, ct) => { ct.ThrowIfCancellationRequested(); Now += d; return Task.CompletedTask; });

        public async Task SendAsync(int megabytes)
        {
            for (var i = 0; i < megabytes; i++) await Pacer.WaitAsync(Mb, CancellationToken.None);
        }
    }

    [Fact]
    public async Task SpeedLimit_SpreadsTheData()
    {
        var rig = new Rig(10 * Mb, _ => Calm);
        await rig.SendAsync(101);
        Assert.Equal(10, rig.Now.TotalSeconds, 0.05);
    }

    [Fact]
    public async Task NoLimit_CalmHost_NeverWaits()
    {
        var rig = new Rig(0, _ => Calm);
        await rig.SendAsync(1000);
        Assert.Equal(TimeSpan.Zero, rig.Now);
        Assert.Equal(0, rig.Pacer.Pauses);
    }

    [Fact]
    public async Task IdleTime_IsNotSavedUpForABurst()
    {
        var rig = new Rig(10 * Mb, _ => Calm);
        await rig.SendAsync(1);
        rig.Now += TimeSpan.FromMinutes(1);
        var before = rig.Now;
        await rig.SendAsync(51);
        Assert.InRange((rig.Now - before).TotalSeconds, 4.7, 5.05);
    }

    [Fact]
    public async Task BusyHost_PausesUntilItRecovers()
    {
        var rig = new Rig(0, r => r.Now < TimeSpan.FromSeconds(9) ? Busy : Calm);
        await rig.SendAsync(100);
        Assert.Equal(1, rig.Pacer.Pauses);
        Assert.Equal(10, rig.Pacer.Paused.TotalSeconds);
        Assert.False(rig.Pacer.Slowed);
        Assert.Null(rig.Progress.Note);
        Assert.Contains("memory available", rig.Pacer.FirstReason);
    }

    [Fact]
    public async Task AlwaysBusyHost_StillFinishes_WithinThePauseBudget()
    {
        var rig = new Rig(0, _ => Busy, options: new BackupOptions { MaxPauseMinutes = 2 });
        await rig.SendAsync(1000);
        Assert.InRange(rig.Pacer.Paused.TotalSeconds, 118, 126);
        Assert.True(rig.Pacer.Slowed);
        // 1000 MB at 5 MB/s plus the pauses
        Assert.InRange(rig.Now.TotalSeconds, 300, 340);
        Assert.StartsWith("Slowed down", rig.Progress.Note);
    }

    [Fact]
    public async Task OnePause_IsShorterThanDatabaseTimeouts()
    {
        var rig = new Rig(0, _ => Busy);
        await rig.SendAsync(1);
        Assert.InRange(rig.Pacer.Paused.TotalSeconds, 44, 48);
    }

    [Fact]
    public async Task PausingOff_IgnoresTheHost_ButRecordsIt()
    {
        var rig = new Rig(0, _ => Busy, pause: false);
        await rig.SendAsync(10);
        Assert.Equal(TimeSpan.Zero, rig.Now);
        Assert.Equal(50L * Mb, rig.Pacer.LowestMemory);
    }

    [Fact]
    public async Task PacedStream_PassesDataAndCounts()
    {
        var progress = new RunProgress();
        using var sink = new MemoryStream();
        await using var s = new PacedStream(sink, new Pacer(0, new BackupOptions(), false, progress), progress);
        await s.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
        s.Write([4, 5], 0, 2);
        Assert.Equal([1, 2, 3, 4, 5], sink.ToArray());
        Assert.Equal(5, s.Written);
        Assert.Equal(5, progress.Bytes);
    }
}

public class ScheduleHealthTests
{
    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.Zero);

    private static BackupTarget Daily() => new()
    {
        Name = "db", Folder = "db", Schedule = "0 3 * * *", TimeoutMinutes = 120, UpdatedAt = At(1, 0),
    };

    [Fact]
    public void Missed_OnlyWhenAnOccurrencePassedWhileDown()
    {
        Assert.Equal(At(11, 3), Scheduler.Missed("0 3 * * *", At(10, 3), At(11, 8), TimeZoneInfo.Utc));
        Assert.Null(Scheduler.Missed("0 3 * * *", At(11, 3), At(11, 8), TimeZoneInfo.Utc));
        // Started at 03:00 and cut short by a crash: not repeated
        Assert.Null(Scheduler.Missed("0 3 * * *", At(11, 3).AddSeconds(5), At(11, 3, 40), TimeZoneInfo.Utc));
    }

    [Fact]
    public void Overdue_AfterTheNextRunShouldHaveFinished()
    {
        var t = Daily();
        Assert.False(HealthMonitor.IsOverdue(t, At(10, 3), At(11, 5, 59), TimeZoneInfo.Utc));
        Assert.True(HealthMonitor.IsOverdue(t, At(10, 3), At(11, 6, 1), TimeZoneInfo.Utc));
        Assert.True(HealthMonitor.IsOverdue(t, null, At(3, 0), TimeZoneInfo.Utc));
        t.Enabled = false;
        Assert.False(HealthMonitor.IsOverdue(t, null, At(20, 0), TimeZoneInfo.Utc));
    }

    [Fact]
    public void ChangingATarget_RestartsTheClock()
    {
        var t = Daily();
        t.UpdatedAt = At(20, 12);
        Assert.False(HealthMonitor.IsOverdue(t, At(10, 3), At(20, 13), TimeZoneInfo.Utc));
    }

    [Fact]
    public void DiskProblem_NamesTheLargestBackupThatDoesNotFit()
    {
        const long gb = 1024L * 1024 * 1024;
        (string, long?)[] targets = [("small", gb), ("big", 10 * gb), ("new", null)];
        Assert.Null(HealthMonitor.DiskProblem(targets, 13 * gb));
        Assert.Equal("big", HealthMonitor.DiskProblem(targets, 11 * gb)?.Name);
        Assert.Null(HealthMonitor.DiskProblem(targets, null));
        Assert.Null(HealthMonitor.DiskProblem([("new", null)], 0));
    }
}

public class VerifyPlanTests
{
    private static BackupTarget Target(Engine e, string? container = "db") => new()
    {
        Name = "t", Folder = "t", Engine = e, Mode = ExecutionMode.DockerExec, ContainerName = container,
    };

    [Theory]
    [InlineData(Engine.PostgreSql)]
    [InlineData(Engine.MySql)]
    [InlineData(Engine.MariaDb)]
    [InlineData(Engine.MongoDb)]
    [InlineData(Engine.Redis)]
    public void Plans_NeverCarryTheRealPassword(Engine e)
    {
        var plan = VerifyPlans.Build(Target(e), new Credentials("app", "real-secret", "shop"), "image", "/tmp/f");
        var all = plan.Env.Values.Concat(plan.ExecEnv.Values).Concat(plan.Load).Concat(plan.Cmd ?? []).Concat(plan.Ready ?? []).Concat(plan.Count ?? []);
        Assert.DoesNotContain(all, v => v.Contains("real-secret"));
        Assert.Contains(plan.Load, a => a.Contains("/tmp/f"));
    }

    [Fact]
    public void Postgres_UsesTheOriginalUserAndDatabase()
    {
        var plan = VerifyPlans.Build(Target(Engine.PostgreSql), new Credentials("app", "x", "shop"), "postgres:17", "/tmp/f");
        Assert.Equal("app", plan.Env["POSTGRES_USER"]);
        Assert.Equal("shop", plan.Env["POSTGRES_DB"]);
        Assert.Contains("127.0.0.1", plan.Ready!);
    }

    [Fact]
    public void Unsupported_WithoutAContainerOrForSomeEngines()
    {
        Assert.Null(VerifyPlans.UnsupportedReason(Target(Engine.MongoDb)));
        Assert.Null(VerifyPlans.UnsupportedReason(Target(Engine.Sqlite, null)));
        Assert.NotNull(VerifyPlans.UnsupportedReason(Target(Engine.MongoDb, null)));
        Assert.NotNull(VerifyPlans.UnsupportedReason(Target(Engine.SqlServer)));
        Assert.NotNull(VerifyPlans.UnsupportedReason(Target(Engine.Custom)));
    }

    [Fact]
    public void PostgresErrors_IgnoreRolesOnly()
    {
        const string stderr = "psql:/tmp/f:12: ERROR:  role \"reader\" does not exist\r\n"
            + "psql:/tmp/f:3: ERROR:  current user cannot be dropped\n"
            + "psql:/tmp/f:9: ERROR:  role \"postgres\" already exists\n"
            + "psql:/tmp/f:4: NOTICE:  table \"t\" does not exist, skipping\n"
            + "psql:/tmp/f:40: ERROR:  relation \"t\" does not exist\r\n";
        Assert.Equal(["psql:/tmp/f:40: ERROR:  relation \"t\" does not exist"], VerifyPlans.PostgresErrors(stderr));
    }

    [Fact]
    public void MemoryAdvice_OnlyWithoutALimit()
    {
        var c = new ContainerDetails("id", "mongo", "mongo:7", true, new Dictionary<string, string>(), new Dictionary<string, string>());
        Assert.Contains("wiredTigerCacheSizeGB", EngineCatalog.MemoryAdvice(Engine.MongoDb, c));
        Assert.Null(EngineCatalog.MemoryAdvice(Engine.MongoDb, c with { MemoryLimit = 1 }));
    }

    [Fact]
    public void Labels_SetSpeedLimitAndVerification()
    {
        var labels = new Dictionary<string, string>
        {
            ["acopy.enable"] = "true", ["acopy.max_mb_per_second"] = "20", ["acopy.verify_days"] = "7",
            ["acopy.jobs.a.database"] = "a", ["acopy.jobs.b.max_mb_per_second"] = "0",
        };
        var configs = LabelConfig.Parse("acopy", labels, "mongo", "mongo:7").Configs;
        Assert.Equal([20, 0], configs.Select(c => c.MaxMbPerSecond));
        Assert.All(configs, c => Assert.Equal(7, c.VerifyEveryDays));
    }
}
