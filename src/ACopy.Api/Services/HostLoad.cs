using System.Globalization;

namespace ACopy.Api.Services;

/// <summary>
/// One reading of the Docker host's memory and pressure. <c>/proc/meminfo</c> and <c>/proc/pressure</c> are not
/// namespaced, so a container sees the host's values. Pressure is the "full" share of the last 10 s (percent of
/// time in which nothing could run because everything waited); null when the kernel has no PSI.
/// </summary>
public record HostSample(long MemTotal, long MemAvailable, double? MemoryPressure, double? DiskPressure)
{
    public override string ToString() =>
        $"{Notifier.FormatSize(MemAvailable)} of {Notifier.FormatSize(MemTotal)} memory available"
        + (MemoryPressure is { } m ? $", memory pressure {m.ToString("0", CultureInfo.InvariantCulture)} %" : "")
        + (DiskPressure is { } d ? $", disk pressure {d.ToString("0", CultureInfo.InvariantCulture)} %" : "");
}

public static class HostLoad
{
    /// <summary>Null where the host does not expose these files (not Linux).</summary>
    public static HostSample? Read()
    {
        try
        {
            return Parse(File.ReadAllText("/proc/meminfo"), TryRead("/proc/pressure/memory"), TryRead("/proc/pressure/io"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static HostSample? Parse(string meminfo, string? memoryPressure, string? ioPressure)
    {
        long total = 0, available = 0;
        foreach (var line in meminfo.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !long.TryParse(parts[1], out var kb)) continue;
            if (parts[0] == "MemTotal:") total = kb * 1024;
            else if (parts[0] == "MemAvailable:") available = kb * 1024;
        }
        return total == 0 ? null : new HostSample(total, available, Full(memoryPressure), Full(ioPressure));
    }

    /// <summary>
    /// Why a backup should hold off, or null when the host is fine. <paramref name="resuming"/> asks for some
    /// headroom beyond the limits, so a paused backup does not flip on and off around them.
    /// </summary>
    internal static string? BusyReason(HostSample s, BackupOptions o, bool resuming = false)
    {
        var minFree = s.MemTotal / 100.0 * o.MinFreeMemoryPercent * (resuming ? 1.25 : 1);
        if (s.MemAvailable < minFree)
            return $"only {Notifier.FormatSize(s.MemAvailable)} of {Notifier.FormatSize(s.MemTotal)} memory available";
        var factor = resuming ? 0.5 : 1;
        if (o.MaxMemoryPressure > 0 && s.MemoryPressure > o.MaxMemoryPressure * factor) return $"memory pressure {s.MemoryPressure:0} %";
        if (o.MaxDiskPressure > 0 && s.DiskPressure > o.MaxDiskPressure * factor) return $"disk pressure {s.DiskPressure:0} %";
        return null;
    }

    private static string? TryRead(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>"full avg10=1.23 …" → 1.23</summary>
    private static double? Full(string? psi)
    {
        var line = psi?.Split('\n').FirstOrDefault(l => l.StartsWith("full ", StringComparison.Ordinal));
        var avg = line?.Split(' ').FirstOrDefault(p => p.StartsWith("avg10=", StringComparison.Ordinal))?["avg10=".Length..];
        return double.TryParse(avg, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}
