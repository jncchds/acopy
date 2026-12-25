using System.Diagnostics;

namespace ACopy.Api.Services;

/// <summary>What a run is doing right now — shown live in the UI and written to the container log.</summary>
public class RunProgress
{
    private long _bytes;
    private readonly Queue<(TimeSpan At, long Bytes)> _window = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>Queued, Dumping, Finishing, Uploading, Restoring or Verifying.</summary>
    public volatile string Phase = "Queued";
    /// <summary>Why the dump is on hold or slowed down, if it is.</summary>
    public volatile string? Note;
    /// <summary>Uncompressed size of the last successful dump, as an estimate for this one.</summary>
    public long? ExpectedBytes { get; set; }
    public DateTimeOffset? StartedAt { get; set; }

    public long Bytes => Interlocked.Read(ref _bytes);
    public void Reset() { lock (_window) { Interlocked.Exchange(ref _bytes, 0); _window.Clear(); } }
    public void Add(int n)
    {
        lock (_window)
        {
            var total = Interlocked.Add(ref _bytes, n);
            var now = _clock.Elapsed;
            if (_window.Count > 0 && now - _window.Last().At < TimeSpan.FromMilliseconds(500)) return;
            _window.Enqueue((now, total));
            while (_window.Count > 2 && now - _window.Peek().At > TimeSpan.FromSeconds(15)) _window.Dequeue();
        }
    }

    /// <summary>Average over about the last 15 seconds.</summary>
    public long BytesPerSecond
    {
        get
        {
            lock (_window)
            {
                if (_window.Count == 0) return 0;
                var (at, bytes) = _window.Peek();
                var seconds = (_clock.Elapsed - at).TotalSeconds;
                return seconds < 0.5 ? 0 : (long)((Bytes - bytes) / seconds);
            }
        }
    }
}

/// <summary>
/// Decides how fast a dump may flow. Holding back the reader of a dump tool's output blocks the tool, which in turn
/// stops asking the database for more — the only brake that works on the database's own reads, whatever the engine
/// and wherever the tool runs.
/// <list type="bullet">
/// <item>A speed limit, in bytes of uncompressed dump per second.</item>
/// <item>A pause while the host is short of memory or its disk is saturated. One pause lasts at most
/// <see cref="MaxSinglePause"/> and is followed by a trickle, because databases drop clients that stop reading for
/// too long (MySQL's net_write_timeout is 60 s). After <see cref="BackupOptions.MaxPauseMinutes"/> of pauses in one run
/// the dump only slows down to the trickle speed, so a host that is always busy still gets its backup.</item>
/// </list>
/// </summary>
internal sealed class Pacer(
    long bytesPerSecond, BackupOptions options, bool pauseWhenBusy, RunProgress progress,
    Func<HostSample?>? sample = null, Func<TimeSpan>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    internal const long TrickleBytesPerSecond = 5 * 1024 * 1024;
    internal static readonly TimeSpan MaxSinglePause = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxCatchUp = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan TrickleFor = TimeSpan.FromSeconds(5);

    private readonly Func<HostSample?> _sample = sample ?? HostLoad.Read;
    private readonly Func<TimeSpan> _clock = clock ?? Clock();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    private TimeSpan? _nextSample;
    private TimeSpan _nextSend;
    private bool _trickle;

    public TimeSpan Paused { get; private set; }
    public int Pauses { get; private set; }
    public bool Slowed { get; private set; }
    public string? FirstReason { get; private set; }
    public HostSample? First { get; private set; }
    public HostSample? Last { get; private set; }
    public long? LowestMemory { get; private set; }
    public double? HighestMemoryPressure { get; private set; }
    public double? HighestDiskPressure { get; private set; }

    private static Func<TimeSpan> Clock()
    {
        var sw = Stopwatch.StartNew();
        return () => sw.Elapsed;
    }

    /// <summary>Waits until another <paramref name="count"/> bytes may pass.</summary>
    public async ValueTask WaitAsync(int count, CancellationToken ct)
    {
        if (_nextSample == null || _clock() >= _nextSample) await CheckHostAsync(ct);

        var rate = !_trickle ? bytesPerSecond
            : bytesPerSecond > 0 ? Math.Min(bytesPerSecond, TrickleBytesPerSecond) : TrickleBytesPerSecond;
        if (rate <= 0) return;
        var now = _clock();
        // Make up for timers that fire late, but do not save up idle time for a burst
        if (_nextSend < now - MaxCatchUp) _nextSend = now - MaxCatchUp;
        var wait = _nextSend - now;
        _nextSend += TimeSpan.FromSeconds((double)count / rate);
        if (wait > TimeSpan.FromMilliseconds(15)) await _delay(wait, ct);
    }

    private async Task CheckHostAsync(CancellationToken ct)
    {
        var s = Sample();
        var reason = s == null || !pauseWhenBusy ? null : HostLoad.BusyReason(s, options);
        if (reason == null)
        {
            _trickle = false;
            progress.Note = null;
            _nextSample = _clock() + SampleEvery;
            return;
        }

        FirstReason ??= reason;
        var budget = TimeSpan.FromMinutes(Math.Max(0, options.MaxPauseMinutes)) - Paused;
        if (budget > TimeSpan.Zero)
        {
            Pauses++;
            var began = _clock();
            var until = began + (budget < MaxSinglePause ? budget : MaxSinglePause);
            while (reason != null && _clock() < until)
            {
                progress.Note = $"Paused: {reason}";
                await _delay(TimeSpan.FromSeconds(2), ct);
                reason = Sample() is { } again ? HostLoad.BusyReason(again, options, resuming: true) : null;
            }
            Paused += _clock() - began;
        }

        _trickle = reason != null;
        Slowed |= _trickle;
        progress.Note = reason == null ? null : $"Slowed down: {reason}";
        _nextSample = _clock() + (_trickle ? TrickleFor : SampleEvery);
    }

    private HostSample? Sample()
    {
        if (_sample() is not { } s) return null;
        First ??= s;
        Last = s;
        LowestMemory = Math.Min(LowestMemory ?? long.MaxValue, s.MemAvailable);
        if (s.MemoryPressure is { } m) HighestMemoryPressure = Math.Max(HighestMemoryPressure ?? 0, m);
        if (s.DiskPressure is { } d) HighestDiskPressure = Math.Max(HighestDiskPressure ?? 0, d);
        return s;
    }

    /// <summary>Lines for the run log.</summary>
    public IEnumerable<string> Summary()
    {
        if (First != null)
        {
            yield return $"host at start: {First}";
            yield return $"host during the dump: lowest available memory {Notifier.FormatSize(LowestMemory)}"
                + (HighestMemoryPressure is { } m ? $", highest memory pressure {m:0} %" : "")
                + (HighestDiskPressure is { } d ? $", highest disk pressure {d:0} %" : "");
        }
        if (Pauses > 0) yield return $"paused {Pauses}× for {Paused.TotalSeconds:0} s in total to let the host recover (first: {FirstReason})";
        if (Slowed) yield return $"slowed to {Notifier.FormatSize(TrickleBytesPerSecond)}/s at times because the host stayed busy";
        if (bytesPerSecond > 0) yield return $"speed limit: {Notifier.FormatSize(bytesPerSecond)}/s";
    }
}

/// <summary>Counts what passes through (the uncompressed dump) and holds it back as the <see cref="Pacer"/> says.</summary>
internal sealed class PacedStream(Stream inner, Pacer pacer, RunProgress progress) : Stream
{
    public long Written { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => Written; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) =>
        WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        await pacer.WaitAsync(buffer.Length, ct);
        await inner.WriteAsync(buffer, ct);
        Written += buffer.Length;
        progress.Add(buffer.Length);
    }
}
