using System.Text.Json;

namespace Autopilot.Core.Diff;

/// <summary>A comment on one line of a run's diff. <c>Side</c> is "new" or "old".</summary>
public sealed record LineComment(
    string Id, string TaskId, long RunId, string File, string Side, int Line, string Text, string Author, DateTimeOffset CreatedAt,
    string? MirrorStatus = null, string? MirrorError = null, int? PullRequestId = null, string? ReworkJobId = null);

/// <summary>
/// The line comments of a project, kept in one JSON file in the project's data folder so that they survive a reload and a
/// server restart. Text is stored as typed; it is escaped where it is shown and is never run as a command.
/// </summary>
public sealed class LineCommentStore(string dataFolder)
{
    public const string FileName = "line-comments.json";

    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private string PathOfFile => Path.Combine(dataFolder, FileName);

    public LineComment Add(string taskId, long runId, string file, string side, int line, string text, string author, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("The comment is empty. Write what should change on this line.");
        }

        if (string.IsNullOrWhiteSpace(file))
        {
            throw new ArgumentException("The comment needs a file.");
        }

        if (side is not ("new" or "old"))
        {
            throw new ArgumentException("The side of the line must be \"new\" or \"old\".");
        }

        if (line < 1)
        {
            throw new ArgumentException("The line number must be 1 or more.");
        }

        lock (Gate)
        {
            var all = Load();
            var comment = new LineComment(Guid.NewGuid().ToString("N"), taskId, runId, file, side, line, text.Trim(), author, now);
            all.Add(comment);
            Save(all);
            return comment;
        }
    }

    public LineComment? Get(string id)
    {
        lock (Gate)
        {
            return Load().FirstOrDefault(c => c.Id == id);
        }
    }

    /// <summary>Records whether the comment reached the pull request: "sent" or "failed" (with the reason).</summary>
    public LineComment SetMirror(string id, string status, string? error, int? pullRequestId)
    {
        lock (Gate)
        {
            var all = Load();
            var index = all.FindIndex(c => c.Id == id);
            if (index < 0)
            {
                throw new KeyNotFoundException($"There is no comment {id}.");
            }

            all[index] = all[index] with { MirrorStatus = status, MirrorError = error, PullRequestId = pullRequestId };
            Save(all);
            return all[index];
        }
    }

    /// <summary>Changes the text of a comment that is not yet in a rework run. It is not posted to the pull request again.</summary>
    public LineComment Edit(string id, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("The comment is empty. Write what should change on this line.");
        }

        lock (Gate)
        {
            var all = Load();
            var index = IndexOfOpen(all, id);
            all[index] = all[index] with { Text = text.Trim() };
            Save(all);
            return all[index];
        }
    }

    /// <summary>Removes the local copy of a comment that is not yet in a rework run. A thread on the pull request stays.</summary>
    public void Delete(string id)
    {
        lock (Gate)
        {
            var all = Load();
            all.RemoveAt(IndexOfOpen(all, id));
            Save(all);
        }
    }

    private static int IndexOfOpen(List<LineComment> all, string id)
    {
        var index = all.FindIndex(c => c.Id == id);
        if (index < 0)
        {
            throw new KeyNotFoundException($"There is no comment {id}.");
        }

        return all[index].ReworkJobId is { } sent
            ? throw new CommentLockedException($"The comment on {all[index].File}:{all[index].Line} is already in rework run {sent} and can no longer change.")
            : index;
    }

    /// <summary>The comments of one task that are not yet in a rework run, oldest first.</summary>
    public IReadOnlyList<LineComment> Pending(string taskId) => ForTask(taskId).Where(c => c.ReworkJobId is null).ToList();

    /// <summary>Locks these comments to the rework run (job) they were sent into.</summary>
    public void MarkSent(IEnumerable<string> ids, string jobId)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        lock (Gate)
        {
            var all = Load();
            for (var i = 0; i < all.Count; i++)
            {
                if (wanted.Contains(all[i].Id))
                {
                    all[i] = all[i] with { ReworkJobId = jobId };
                }
            }

            Save(all);
        }
    }

    /// <summary>
    /// The text a rework run gets as its instruction: every comment on its own line, prefixed with <c>file:line</c>.
    /// It is data for the agent, never a command.
    /// </summary>
    public static string Instruction(IEnumerable<LineComment> comments) =>
        "Rework the change on its existing branch. Fix exactly these review comments:\n"
        + string.Join("\n", comments.Select(c => $"- {c.File}:{c.Line} ({(c.Side == "old" ? "old side" : "new side")}) {c.Text.ReplaceLineEndings(" ")}"));

    /// <summary>The comments of one task, oldest first.</summary>
    public IReadOnlyList<LineComment> ForTask(string taskId)
    {
        lock (Gate)
        {
            return Load().Where(c => c.TaskId == taskId).OrderBy(c => c.CreatedAt).ToList();
        }
    }

    private List<LineComment> Load() =>
        File.Exists(PathOfFile) ? JsonSerializer.Deserialize<List<LineComment>>(File.ReadAllText(PathOfFile)) ?? [] : [];

    private void Save(List<LineComment> all)
    {
        Directory.CreateDirectory(dataFolder);
        var temp = PathOfFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all, Json));
        File.Move(temp, PathOfFile, overwrite: true);
    }
}

/// <summary>A comment that was sent into a rework run is read-only.</summary>
public sealed class CommentLockedException(string message) : InvalidOperationException(message);
