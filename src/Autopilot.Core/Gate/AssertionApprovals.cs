using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Gate;

/// <summary>
/// One changed assertion of an existing test file: the line the base had and the line the change has instead (ADR 0203).
/// An empty <paramref name="New"/> is a removed assertion. For a <see cref="SwitchedOff"/> one it starts with the code that was added.
/// </summary>
public sealed record AssertionChange(string File, string Old, string New)
{
    /// <summary>The test method the line was in (ADR 0285): an approval covers the change in that one. Null when it is not identified.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Test { get; init; }

    /// <summary>
    /// Set when no test name tells where the line was: what the file was and became. An approval then covers this change of the
    /// file and nothing else (ADR 0285). Null with a test name, and in a record stored before test names.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unidentified { get; init; }

    /// <summary>The test method is not in the changed file any more.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TestGone { get; init; }

    /// <summary>Code was added before or around the assertion that can keep it from running or from failing (ADR 0340).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SwitchedOff { get; init; }

    /// <summary>
    /// Set when a line of an unidentified test is asked again and its earlier approval was for another state of the file. Only for
    /// what a person reads: it is not part of what an approval covers, so an approval is stored without it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangedSinceApproval { get; init; }

    /// <summary>
    /// Where the line was, as the park reason, the command and the task comment say it after the change. Empty only for a record
    /// from before test names.
    /// </summary>
    [JsonIgnore]
    public string Place => (Test, Unidentified) switch
    {
        (not null, _) => $" in `{Test}`",
        (null, not null) => " in a test that was not identified; the approval covers only this state of the file"
            + (ChangedSinceApproval ? " (the file changed since the approval)" : string.Empty),
        _ => string.Empty,
    } + (TestGone ? ": this test method no longer exists" : string.Empty)
        + (SwitchedOff ? ": with the added code the assertion may no longer run or fail" : string.Empty);
}

/// <summary>The assertion changes a gate run held for a person (pending) or a person approved, for one task and one head commit.</summary>
public sealed record AssertionApprovalEntry(string TaskId, string Head, IReadOnlyList<AssertionChange> Changes, DateTimeOffset At);

/// <summary>The content of <c>assertion-approvals.json</c>.</summary>
public sealed record AssertionApprovalData(List<AssertionApprovalEntry> Pending, List<AssertionApprovalEntry> Approved);

/// <summary>
/// The assertion changes of existing tests that the gate holds for a person instead of rejecting (ADR 0203), kept in
/// <c>assertion-approvals.json</c> in the project folder of the workspace. A hold is the list the person sees in the Inbox;
/// approving it records exactly that list for the task and the head commit that was gated.
/// </summary>
public sealed class AssertionApprovalStore(string folder)
{
    public const string FileName = "assertion-approvals.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly Lock Gate = new();

    private string PathOfFile => Path.Combine(folder, FileName);

    /// <summary>Keeps the changes a gate run holds for the task; an earlier hold of the same task is replaced.</summary>
    public void Hold(string taskId, string head, IReadOnlyList<AssertionChange> changes, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentNullException.ThrowIfNull(changes);
        lock (Gate)
        {
            var data = Read();
            data.Pending.RemoveAll(e => e.TaskId == taskId);
            data.Pending.Add(new AssertionApprovalEntry(taskId, head, changes, at));
            Write(data);
        }
    }

    /// <summary>The hold of the task, or null.</summary>
    public AssertionApprovalEntry? Pending(string taskId)
    {
        lock (Gate)
        {
            return Read().Pending.FirstOrDefault(e => e.TaskId == taskId);
        }
    }

    /// <summary>
    /// Approves the changes the task is held for: they are recorded with the head commit that was gated, and the hold ends.
    /// False, and nothing changes, when the task has no hold.
    /// </summary>
    public bool Approve(string taskId, DateTimeOffset at)
    {
        lock (Gate)
        {
            var data = Read();
            if (data.Pending.FirstOrDefault(e => e.TaskId == taskId) is not { } held)
            {
                return false;
            }

            data.Pending.Remove(held);
            data.Approved.Add(held with { Changes = [.. held.Changes.Select(c => c with { ChangedSinceApproval = false })], At = at });
            Write(data);
            return true;
        }
    }

    /// <summary>Drops the hold of a task that no longer waits (closed, or its gate passed).</summary>
    public void Clear(string taskId)
    {
        lock (Gate)
        {
            var data = Read();
            if (data.Pending.RemoveAll(e => e.TaskId == taskId) > 0)
            {
                Write(data);
            }
        }
    }

    /// <summary>The changes of the task a person approved (every head commit).</summary>
    public IReadOnlyList<AssertionChange> ApprovedChanges(string taskId)
    {
        lock (Gate)
        {
            return [.. Read().Approved.Where(e => e.TaskId == taskId).SelectMany(e => e.Changes)];
        }
    }

    private AssertionApprovalData Read()
    {
        try
        {
            var read = File.Exists(PathOfFile) ? JsonSerializer.Deserialize<AssertionApprovalData>(File.ReadAllText(PathOfFile), Options) : null;
            return new AssertionApprovalData(read?.Pending ?? [], read?.Approved ?? []);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new AssertionApprovalData([], []);
        }
    }

    private void Write(AssertionApprovalData data)
    {
        Directory.CreateDirectory(folder);
        var temp = PathOfFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(data, Options));
        File.Move(temp, PathOfFile, overwrite: true);
    }
}

/// <summary>What approves a changed assertion of an existing test (ADR 0203): a line in the task text, or a person's approval of the held change.</summary>
public static partial class AssertionApprovals
{
    /// <summary>The line in a task text that approves assertion changes up front: <c>Allowed assertion changes: path/to/TestFile.cs, other/File.cs</c>.</summary>
    public const string TaskLine = "Allowed assertion changes:";

    [GeneratedRegex(@"^\s*(?:[-*]\s*)?Allowed assertion changes\s*:\s*(?<paths>.+?)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex AllowedLine();

    /// <summary>
    /// The test file paths the task text approves changes in: each <c>Allowed assertion changes:</c> line gives paths split at
    /// commas or semicolons, with '/' or '\', and optional backticks. A path is the whole repository-relative path, never a pattern.
    /// </summary>
    public static IReadOnlyList<string> PreApprovedPaths(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return [];
        }

        return [.. AllowedLine().Matches(body)
            .SelectMany(m => m.Groups["paths"].Value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(p => p.Trim('`', ' ', '"', '\'').Replace('\\', '/').TrimStart('/'))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// The changes that nothing approves: not the task text for their file, and not an earlier approval of the very same change.
    /// One approval covers one change: a second equal line removed later is not approved by it.
    /// </summary>
    /// <param name="personOnly">Files the task text cannot approve: they lost assertions, which only a person approves (ADR 0285).</param>
    public static IReadOnlyList<AssertionChange> Unapproved(IReadOnlyList<AssertionChange> changes, string taskId, string? taskBody, AssertionApprovalStore? store, IReadOnlySet<string>? personOnly = null)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var allowed = PreApprovedPaths(taskBody);
        var earlierApprovals = store?.ApprovedChanges(taskId) ?? [];
        var approved = earlierApprovals.ToList();
        bool PersonOnly(AssertionChange c) => personOnly?.Contains(c.File) == true;
        var open = changes
            .Where(c => PersonOnly(c) || !allowed.Contains(c.File.Replace('\\', '/').TrimStart('/'), StringComparer.OrdinalIgnoreCase))
            .Where(c => !approved.Remove(c))
            .ToList();
        // A record stored before test names (neither field) still covers its change in a file that lost no assertion.
        open.RemoveAll(c => !PersonOnly(c)
            && approved.FirstOrDefault(a => a.Test is null && a.Unidentified is null && a.File == c.File && a.Old == c.Old && a.New == c.New) is { } earlier
            && approved.Remove(earlier));
        return [.. open.Select(c => ApprovedForAnotherState(c, earlierApprovals) ? c with { ChangedSinceApproval = true } : c)];
    }

    // The same line of the same file was approved, only for other states of the file than the one it has now.
    private static bool ApprovedForAnotherState(AssertionChange change, IReadOnlyList<AssertionChange> approved)
    {
        if (change.Unidentified is null)
        {
            return false;
        }

        var states = approved.Where(a => a.File == change.File && a.Old == change.Old && a.New == change.New && a.Unidentified is not null)
            .Select(a => a.Unidentified)
            .ToList();
        return states.Count > 0 && !states.Contains(change.Unidentified);
    }

    /// <summary>The text a held task is parked with: each changed assertion with its file, the old line and the new line.</summary>
    public static string HoldReason(IReadOnlyList<AssertionChange> changes)
    {
        var text = new StringBuilder("The gate passed everything else, but the change edits, removes or switches off existing assertions. A person approves these assertion changes, or sends the task back:");
        foreach (var change in changes)
        {
            text.Append("\n- ").Append(change.File).Append(": `").Append(change.Old).Append('`');
            _ = change.New.Length == 0 ? text.Append(" (removed)") : text.Append(" -> `").Append(change.New).Append('`');
            text.Append(change.Place);
        }

        return text.ToString();
    }
}
