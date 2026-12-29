using System.Globalization;

namespace Autopilot.Core.Pool;

/// <summary>
/// The words of an agent process that was killed (exit code 137, SIGKILL) and who did it. A kill by Autopilot itself (its time
/// limit, a stop, a cleanup) says so and names the cause; a kill nobody at Autopilot did is a host failure (ADR 0309, which
/// extends ADR 0070) and carries what the machine looked like at that moment.
/// </summary>
public static class AgentKill
{
    public const int SigKillExitCode = 137;

    /// <summary>The words that mark a kill from outside; <see cref="HostFailures.IsText"/> recognises them.</summary>
    public const string OutsideMarker = "was killed from outside (SIGKILL, exit code 137)";

    /// <summary>The words that mark a run Autopilot ended itself; such a failure is never a host failure.</summary>
    public const string ByAutopilotMarker = "ended by Autopilot";

    public static string Outside(string agent, string? diagnostics)
    {
        var text = $"{agent} {OutsideMarker}. Autopilot did not end it (no time limit, call limit, stop or cleanup was running), so something else sent SIGKILL.";
        return string.IsNullOrWhiteSpace(diagnostics) ? text : $"{text} {diagnostics}";
    }

    /// <summary>The words for a run Autopilot ended: <paramref name="cause"/> names the limit or the cleanup, for example "time limit".</summary>
    public static string ByAutopilot(string agent, string cause, string detail) =>
        $"{agent} {detail} and was {ByAutopilotMarker} ({cause}).";

    public static bool IsOutside(string? message) =>
        message is not null && message.Contains(OutsideMarker, StringComparison.OrdinalIgnoreCase);

    public static bool IsByAutopilot(string? message) =>
        message is not null && message.Contains(ByAutopilotMarker, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// What a Linux machine says about its memory, for the failure record of a run killed from outside: the free memory and the
/// memory pressure at that moment, and the out-of-memory counter of the cgroup the pool runs in. A source the system does not
/// have is left out; nothing here throws.
/// </summary>
public sealed class KillDiagnostics(Func<string, string?> read)
{
    public const string MemInfoPath = "/proc/meminfo";
    public const string PressurePath = "/proc/pressure/memory";
    public const string CgroupPath = "/proc/self/cgroup";
    public const string CgroupRoot = "/sys/fs/cgroup";

    /// <summary>The real files of this machine.</summary>
    public static KillDiagnostics ForThisMachine { get; } = new(ReadFile);

    /// <summary>The text for the failure record, or an empty string when the machine has none of the sources.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (FreeMemory() is { } memory)
        {
            parts.Add(memory);
        }

        if (Pressure() is { } pressure)
        {
            parts.Add(pressure);
        }

        if (OomKills() is { } oom)
        {
            parts.Add(oom);
        }

        return parts.Count == 0 ? string.Empty : $"State of the machine when it ended: {string.Join("; ", parts)}.";
    }

    private string? FreeMemory()
    {
        var text = Safe(MemInfoPath);
        if (text is null)
        {
            return null;
        }

        var available = KiloBytes(text, "MemAvailable:");
        var total = KiloBytes(text, "MemTotal:");
        if (available is null)
        {
            return null;
        }

        return total is { } all
            ? $"free memory {available / 1024} MB of {all / 1024} MB (MemAvailable)"
            : $"free memory {available / 1024} MB (MemAvailable)";
    }

    private string? Pressure()
    {
        var text = Safe(PressurePath);
        if (text is null)
        {
            return null;
        }

        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith("some ", StringComparison.Ordinal) || l.StartsWith("full ", StringComparison.Ordinal))
            .ToList();
        return lines.Count == 0 ? null : $"memory pressure ({string.Join(" | ", lines)})";
    }

    private string? OomKills()
    {
        var cgroups = Safe(CgroupPath);
        var line = cgroups?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal));
        if (line is null)
        {
            return null;
        }

        var relative = line[3..].Trim();
        var events = Safe(CgroupRoot + relative.TrimEnd('/') + "/memory.events");
        if (events is null)
        {
            return null;
        }

        foreach (var entry in events.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = entry.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (pair.Length == 2 && pair[0] == "oom_kill" && long.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                return $"oom_kill counter of the cgroup {count}";
            }
        }

        return null;
    }

    private static long? KiloBytes(string meminfo, string key)
    {
        foreach (var line in meminfo.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith(key, StringComparison.Ordinal))
            {
                continue;
            }

            var number = line[key.Length..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
        }

        return null;
    }

    private string? Safe(string path)
    {
        try
        {
            return read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
