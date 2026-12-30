using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using SysProcess = System.Diagnostics.Process;

namespace Autopilot.Core.Facts;

/// <summary>One <c>dotnet</c> or <c>testhost</c> process: its command line and parent where the system lets us read them.</summary>
public sealed record ListedProcess(string Name, int Pid, string? CommandLine, int? ParentPid, string? Worktree);

/// <summary>
/// Reads the other <c>dotnet</c>/<c>testhost</c> processes of the machine and tells which belong to no worktree (orphans).
/// Used by the slow-step line (<see cref="MachineSnapshot"/>) and by the pool self-check. Reads only; it ends nothing.
/// </summary>
public static partial class DotnetProcesses
{
    private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(5);

    /// <summary>How much of a command line the diagnostic text keeps.</summary>
    public const int CommandLineLimit = 80;

    /// <summary>The processes, never throwing: a read that fails gives what was found before it.</summary>
    public static IReadOnlyList<ListedProcess> Read()
    {
        var own = Environment.ProcessId;
        var found = new List<(string Name, int Pid)>();
        try
        {
            foreach (var name in new[] { "dotnet", "testhost" })
            {
                foreach (var p in SysProcess.GetProcessesByName(name))
                {
                    using (p)
                    {
                        if (p.Id != own)
                        {
                            found.Add((name, p.Id));
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // A list that cannot be read is an empty list in a diagnostic line.
        }

        var details = found.Count == 0 ? [] : ReadDetails();
        return [.. found.Select(f =>
        {
            details.TryGetValue(f.Pid, out var d);
            var worktree = d.CommandLine is null ? null : WorktreePath().Match(d.CommandLine) is { Success: true } m ? m.Value : null;
            return new ListedProcess(f.Name, f.Pid, d.CommandLine, d.Parent, worktree);
        })];
    }

    /// <summary>The processes that no live worktree owns: none named in the command line, or its folder is gone.</summary>
    public static IReadOnlyList<ListedProcess> Orphans(IEnumerable<ListedProcess> all) =>
        [.. all.Where(p => p.Worktree is null || !Directory.Exists(p.Worktree))];

    /// <summary>
    /// A command line made short: each path is cut to its file name, so <c>/usr/share/dotnet/sdk/MSBuild.dll /nodemode:1</c>
    /// reads <c>MSBuild.dll /nodemode:1</c>, and the whole is cut at <see cref="CommandLineLimit"/> characters.
    /// A process whose command line cannot be read is named by its own name only.
    /// </summary>
    public static string ShortCommand(ListedProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (string.IsNullOrWhiteSpace(process.CommandLine))
        {
            return process.Name;
        }

        var tokens = Token().Matches(process.CommandLine)
            .Select(t => t.Value.Trim('"'))
            .Select(FileNameOf)
            .ToList();
        // The host itself ("dotnet", "dotnet.exe") says nothing; what it runs does.
        if (tokens.Count > 1 && tokens[0].StartsWith("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            tokens.RemoveAt(0);
        }

        var text = string.Join(' ', tokens);
        return text.Length <= CommandLineLimit ? text : text[..CommandLineLimit] + "...";
    }

    /// <summary>One process as a line part: <c>dotnet 123 (worktree unknown; MSBuild.dll /nodemode:1; parent 45)</c>.</summary>
    public static string Describe(ListedProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        var parts = new List<string> { process.Worktree ?? "worktree unknown", ShortCommand(process) };
        if (process.ParentPid is { } parent)
        {
            parts.Add($"parent {parent.ToString(CultureInfo.InvariantCulture)}");
        }

        return $"{process.Name} {process.Pid.ToString(CultureInfo.InvariantCulture)} ({string.Join("; ", parts)})";
    }

    private static string FileNameOf(string token)
    {
        // An option such as "/nodemode:1" or "--x" stays; a path is cut to its file name.
        if (token.StartsWith('-') || token.StartsWith('/') && token.IndexOfAny(['/', '\\'], 1) < 0)
        {
            return token;
        }

        var cut = token.LastIndexOfAny(['/', '\\']);
        return cut >= 0 && cut < token.Length - 1 ? token[(cut + 1)..] : token;
    }

    private static Dictionary<int, (string? CommandLine, int? Parent)> ReadDetails()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return ReadProc();
            }

            if (OperatingSystem.IsWindows())
            {
                return ReadCim();
            }
        }
        catch (Exception)
        {
            // Only a hint in a diagnostic line.
        }

        return [];
    }

    private static Dictionary<int, (string? CommandLine, int? Parent)> ReadProc()
    {
        var result = new Dictionary<int, (string?, int?)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            try
            {
                var command = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ').Trim();
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var close = stat.LastIndexOf(')');
                var fields = close >= 0 ? stat[(close + 2)..].Split(' ') : [];
                int? parent = fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;
                result[pid] = (command.Length == 0 ? null : command, parent);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The process ended or is not ours to read.
            }
        }

        return result;
    }

    private static Dictionary<int, (string? CommandLine, int? Parent)> ReadCim()
    {
        var result = new Dictionary<int, (string?, int?)>();
        var info = new ProcessStartInfo("powershell", "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='dotnet.exe' OR Name='testhost.exe'\\\" | ForEach-Object { '' + $_.ProcessId + '|' + $_.ParentProcessId + '|' + $_.CommandLine }\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Autopilot.Core.Process.ProcessStarter.Start(info);
        if (process is null)
        {
            return result;
        }

        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(ListLimit))
        {
            try { process.Kill(true); } catch (Exception) { /* It may have ended already; the list stays empty either way. */ }
            return result;
        }

        foreach (var line in output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('|', 3);
            if (parts.Length == 3 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                int? parent = int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pp) ? pp : null;
                result[pid] = (parts[2].Length == 0 ? null : parts[2], parent);
            }
        }

        return result;
    }

    [GeneratedRegex(@"""[^""]*""|\S+")]
    private static partial Regex Token();

    // The whole folder, from the start of the path, so that its existence can be checked.
    [GeneratedRegex(@"(?<=^|[\s""=])[^\s""=]*worktrees[\\/][^\\/\s""]+[\\/][^\\/\s""]+")]
    private static partial Regex WorktreePath();
}
