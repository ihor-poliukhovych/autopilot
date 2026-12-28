using System.Text.RegularExpressions;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>
/// Maps the stored steps of a task to their agent run folders <c>out\runs\&lt;task&gt;\&lt;n&gt;-&lt;role&gt;</c> (task 604).
/// The store does not keep the folder number, so the k-th step of a folder role, in time order, gets the k-th folder of
/// that role. A step has a log only when its folder holds a servable file; harness steps (gate, publish, merge) have none yet.
/// </summary>
public static partial class StepLogs
{
    [GeneratedRegex(@"^(\d+)-(.+)$")]
    private static partial Regex FolderName();

    /// <summary>The folder role an agent step writes to, or null for a step without an agent run folder.</summary>
    public static string? FolderRole(string role) => role switch
    {
        AgentRunRoles.Builder or AgentRunRoles.Conflicts => "implementer",
        AgentRunRoles.Reviewer => "reviewer",
        AgentRunRoles.SecondOpinion => "secondopinion",
        AgentRunRoles.RedTest => "redtest",
        AgentRunRoles.Triage => "triage",
        _ => null,
    };

    /// <summary>Step id to the log folder relative to <c>out\</c> (for example <c>runs/7/1-implementer</c>), only for steps that have a log.</summary>
    public static IReadOnlyDictionary<long, string> Map(string runFolder, string taskId, IReadOnlyList<AgentRunRecord> runs, bool requireLog = true)
    {
        var result = new Dictionary<long, string>();
        if (!Directory.Exists(runFolder))
        {
            return result;
        }

        var folders = Directory.EnumerateDirectories(runFolder)
            .Select(d => (Dir: d, Match: FolderName().Match(Path.GetFileName(d))))
            .Where(f => f.Match.Success)
            .Select(f => (f.Dir, Number: int.Parse(f.Match.Groups[1].Value), Role: f.Match.Groups[2].Value))
            .OrderBy(f => f.Number)
            .ToList();

        foreach (var group in runs.Where(r => FolderRole(r.Role) is not null)
                     .OrderBy(r => r.StartedAt).ThenBy(r => r.Id)
                     .GroupBy(r => FolderRole(r.Role)!, StringComparer.Ordinal))
        {
            var mine = folders.Where(f => f.Role.Equals(group.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            var k = 0;
            foreach (var run in group)
            {
                // The hook log is written while the run goes on, before any log file exists, so the MCP badge asks for no log file.
                if (k < mine.Count && (!requireLog || HasLog(mine[k].Dir)))
                {
                    result[run.Id] = $"runs/{taskId}/{Path.GetFileName(mine[k].Dir)}";
                }

                k++;
            }
        }

        return result;
    }

    private static bool HasLog(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles().Any(f => !LogFiles.IsBlockedName(f.Name) && f.LinkTarget is null && f.Length > 0 && IsLogFile(f.Name));
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsLogFile(string name) =>
        name.Equals("claude-stderr.txt", StringComparison.OrdinalIgnoreCase) || name.Equals("claude-stdout.json", StringComparison.OrdinalIgnoreCase);
}
