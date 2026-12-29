using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>A conflict update of a published branch that has no result yet (ADR 0310).</summary>
/// <param name="MainHead">The base commit the update merges.</param>
/// <param name="Tries">How often it was started and did not end; a stopped look does not count.</param>
/// <param name="At">When the last one was started or stopped.</param>
public sealed record ConflictUpdateAttempt(string? MainHead, int Tries, DateTimeOffset At);

/// <summary>
/// What the looks at conflicting pull requests share (ADR 0227, 0310): the main head a published task was last put back for, in
/// the workspace database; the claim of the look that works on a task now, a task lock (so it ends with its process); and the
/// update that has no result yet, a small file per task in the project folder, which an older build does not read.
/// </summary>
public sealed class ConflictRequeueStore(Workspace.Workspace workspace, string projectKey, Func<int, bool>? isProcessAlive = null, Func<string, string>? readFile = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The lock key of a task's claim. '@' cannot appear in an id, so it never meets a run lock.</summary>
    public static string ClaimKey(string workItemId) => "@conflict-" + workItemId;

    /// <summary>The claim on the task, to dispose when the look is done with it; null while another look holds it.</summary>
    public IDisposable? TryClaim(string workItemId)
    {
        try
        {
            return new TaskRunLock(workspace, isProcessAlive).Acquire(projectKey, ClaimKey(workItemId), "conflict look", reentrant: false);
        }
        catch (TaskLockHeldException)
        {
            return null;
        }
    }

    /// <summary>
    /// The update of the task without a result, or null. A file that is not JSON counts as none; an I/O or permission error is
    /// thrown to the caller, which stops only that task.
    /// </summary>
    public ConflictUpdateAttempt? Attempt(int taskNumber)
    {
        var path = AttemptPath(taskNumber);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<ConflictUpdateAttempt>((readFile ?? File.ReadAllText)(path), Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SetAttempt(int taskNumber, ConflictUpdateAttempt attempt)
    {
        var path = AttemptPath(taskNumber);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(attempt, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public void ClearAttempt(int taskNumber)
    {
        if (File.Exists(AttemptPath(taskNumber)))
        {
            File.Delete(AttemptPath(taskNumber));
        }
    }

    /// <summary>The full path of the task's attempt file, for a message to a person.</summary>
    public string AttemptFile(int taskNumber) => AttemptPath(taskNumber);

    /// <summary>
    /// Counts one more look in a row at which the attempt file could not be read, and returns the count. The count is a small
    /// file next to the attempt file, never a column or a table (ADR 0310). A count that cannot be stored is 1.
    /// </summary>
    public int NoteUnreadable(int taskNumber)
    {
        var path = AttemptPath(taskNumber) + ".unreadable";
        try
        {
            var count = File.Exists(path) && int.TryParse(File.ReadAllText(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var before) ? before : 0;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, (++count).ToString(CultureInfo.InvariantCulture));
            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    /// <summary>Forgets the count of unreadable looks of the task; never throws.</summary>
    public void ClearUnreadable(int taskNumber)
    {
        try
        {
            var path = AttemptPath(taskNumber) + ".unreadable";
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The count stays; the next readable look tries again.
        }
    }

    private string AttemptPath(int taskNumber) =>
        Path.Combine(workspace.ProjectFolder(projectKey), "conflict-updates", taskNumber.ToString(CultureInfo.InvariantCulture) + ".json");

    /// <summary>The main head the task was last put back for, or null.</summary>
    public string? LastHead(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT main_head FROM pool_conflict_requeues WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId)).FirstOrDefault();
    }

    public void Record(string workItemId, string mainHead, string pullRequest, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT INTO pool_conflict_requeues (project_key, work_item_id, main_head, pull_request, at) VALUES ($k, $i, $h, $p, $t) "
            + "ON CONFLICT (project_key, work_item_id) DO UPDATE SET main_head = $h, pull_request = $p, at = $t",
            ("$k", projectKey), ("$i", workItemId), ("$h", mainHead), ("$p", pullRequest), ("$t", Db.Stamp(at)));
    }
}
