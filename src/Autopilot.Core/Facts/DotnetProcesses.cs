using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using SysProcess = System.Diagnostics.Process;

namespace Autopilot.Core.Facts;

/// <summary>
/// One <c>dotnet</c> or <c>testhost</c> process of the current user: its command line, parent, working folder and worktree where the
/// system lets us read them. <paramref name="ParentAlive"/> is true when the parent is a live process, false when the parent is gone or
/// is the system's reaper (init, systemd, launchd: the parent that died left the process to it), and null when it cannot be told.
/// </summary>
public sealed record ListedProcess(
    string Name, int Pid, string? CommandLine, int? ParentPid, string? Worktree, string? WorkingFolder = null, bool? ParentAlive = null);

/// <summary>
/// Reads the other <c>dotnet</c>/<c>testhost</c> processes of the current user and tells which have no owner (orphans).
/// Used by the slow-step line (<see cref="MachineSnapshot"/>) and by the pool self-check. Reads only; it ends nothing.
/// </summary>
public static partial class DotnetProcesses
{
    private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(10);
    private static readonly string[] Reapers = ["systemd", "init", "launchd"];

    /// <summary>How much of a command line the diagnostic text keeps.</summary>
    public const int CommandLineLimit = 80;

    private sealed record Entry(int Pid, int? Parent, string Name, string? CommandLine, string? WorkingFolder, string? Worktree, bool Mine);

    /// <summary>The processes of the current user, never throwing: a read that fails gives what was found before it.</summary>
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

        if (found.Count == 0)
        {
            return [];
        }

        var table = ReadTable();
        var result = new List<ListedProcess>();
        foreach (var (name, pid) in found)
        {
            // A process of another user is never listed; neither is one whose owner cannot be told.
            if (table is null || !table.TryGetValue(pid, out var entry) || !entry.Mine)
            {
                continue;
            }

            result.Add(new ListedProcess(name, pid, entry.CommandLine, entry.Parent, entry.Worktree, entry.WorkingFolder, ParentAlive(entry, table)));
        }

        return result;
    }

    /// <summary>
    /// The processes that no live owner holds: a process whose worktree (from its command line or working folder) still exists is
    /// owned; so is one whose parent is alive (a build node under a running gate build, a build with a relative path) or cannot be read.
    /// Only a process whose parent is gone or is the system's reaper, with no live worktree, is an orphan.
    /// </summary>
    public static IReadOnlyList<ListedProcess> Orphans(IEnumerable<ListedProcess> all) => [.. all.Where(IsOrphan)];

    private static bool IsOrphan(ListedProcess process) =>
        !(process.Worktree is { } w && Directory.Exists(w))
        && !(process.WorkingFolder is { } f && WorktreeOf([f]) is { } cwdTree && Directory.Exists(cwdTree))
        && process.ParentAlive == false;

    /// <summary>The worktree folder a command line names: each argument is looked at whole, so a path with spaces in quotes stays one path.</summary>
    public static string? WorktreeOf(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        return WorktreeOf(Token().Matches(commandLine).Select(t => t.Value));
    }

    private static string? WorktreeOf(IEnumerable<string> arguments)
    {
        foreach (var argument in arguments)
        {
            if (WorktreePath().Match(argument.Trim('"')) is { Success: true } m)
            {
                return m.Groups["path"].Value;
            }
        }

        return null;
    }

    /// <summary>
    /// A command line made short and safe to store: only the program (<c>MSBuild.dll</c>, <c>VBCSCompiler.dll</c>, <c>build</c>), the
    /// project or file names it names and its node mode (<c>/nodemode:1</c>). Every other argument is left out, since an argument can
    /// hold a secret. A process whose command line cannot be read is named by its own name only.
    /// </summary>
    public static string ShortCommand(ListedProcess process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (string.IsNullOrWhiteSpace(process.CommandLine))
        {
            return process.Name;
        }

        var tokens = Token().Matches(process.CommandLine).Select(t => t.Value.Trim('"')).ToList();
        // The host itself ("dotnet", "dotnet.exe") says nothing; what it runs does.
        if (tokens.Count > 1 && FileNameOf(tokens[0]).StartsWith("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            tokens.RemoveAt(0);
        }

        var kept = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (NodeMode().IsMatch(token))
            {
                kept.Add(token);
            }
            else if (!IsOption(token) && !token.Contains('=', StringComparison.Ordinal)
                && (i == 0 || ProjectFile().IsMatch(token)))
            {
                kept.Add(FileNameOf(token));
            }
        }

        if (kept.Count == 0)
        {
            return process.Name;
        }

        var text = string.Join(' ', kept);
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

    // "-x" and "/x:1" are options; "/usr/share/dotnet/MSBuild.dll" is a path.
    private static bool IsOption(string token) =>
        token.StartsWith('-') || token.StartsWith('/') && token.IndexOfAny(['/', '\\'], 1) < 0;

    private static string FileNameOf(string token)
    {
        var cut = token.LastIndexOfAny(['/', '\\']);
        return cut >= 0 && cut < token.Length - 1 ? token[(cut + 1)..] : token;
    }

    private static bool? ParentAlive(Entry entry, Dictionary<int, Entry> table)
    {
        if (entry.Parent is not { } parent)
        {
            return null;
        }

        if (parent <= 0)
        {
            return null;
        }

        if (!table.TryGetValue(parent, out var owner))
        {
            return false;
        }

        return !Reapers.Contains(owner.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<int, Entry>? ReadTable()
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

            if (OperatingSystem.IsMacOS())
            {
                return ReadPs();
            }
        }
        catch (Exception)
        {
            // Only a hint in a diagnostic line.
        }

        return null;
    }

    private static Dictionary<int, Entry> ReadProc()
    {
        var result = new Dictionary<int, Entry>();
        var uid = UidOf("/proc/self");
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            try
            {
                var stat = File.ReadAllText(Path.Combine(dir, "stat"));
                var open = stat.IndexOf('(', StringComparison.Ordinal);
                var close = stat.LastIndexOf(')');
                var name = open >= 0 && close > open ? stat[(open + 1)..close] : string.Empty;
                var fields = close >= 0 ? stat[(close + 2)..].Split(' ') : [];
                int? parent = fields.Length > 1 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;
                var mine = uid is not null && UidOf(dir) == uid;
                string? command = null;
                string? worktree = null;
                string? cwd = null;
                if (mine)
                {
                    var arguments = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    command = arguments.Length == 0 ? null : string.Join(' ', arguments);
                    worktree = WorktreeOf(arguments);
                    cwd = WorkingFolderOf(dir);
                }

                result[pid] = new Entry(pid, parent, name, command, cwd, worktree, mine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The process ended or is not ours to read.
            }
        }

        return result;
    }

    private static string? UidOf(string procFolder)
    {
        foreach (var line in File.ReadLines(Path.Combine(procFolder, "status")))
        {
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                return line["Uid:".Length..].Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
        }

        return null;
    }

    private static string? WorkingFolderOf(string procFolder)
    {
        try
        {
            return new DirectoryInfo(Path.Combine(procFolder, "cwd")).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"""[^""]*""|\S+")]
    private static partial Regex Token();

    // The whole folder, from the start of the argument (which may hold spaces when it was quoted), so that its existence can be checked.
    [GeneratedRegex(@"^(?:[/-]{0,2}[\w:.\-]+=)?(?<path>.*?worktrees[\\/][^\\/]+[\\/][^\\/]+)")]
    private static partial Regex WorktreePath();

    [GeneratedRegex(@"^[/-]{1,2}nodemode:\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex NodeMode();

    [GeneratedRegex(@"\.(sln|slnx|csproj|fsproj|vbproj|dll|exe)$", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectFile();
}
