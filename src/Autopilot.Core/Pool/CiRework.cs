using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>The branch and the instruction of the next run of a task sent back for red CI (ADR 0251).</summary>
public sealed record CiReworkRequest(string Branch, string Instruction);

/// <summary>
/// Files in a task's run folder for a published task sent back because a check of its pull request failed (ADR 0251).
/// <c>ci-rework.json</c> is read once by the next run, which then works in the published branch; <c>ci-sent-back-head.txt</c>
/// keeps the head commit that was sent back, so one red commit does not send the task back twice.
/// </summary>
public static class CiRework
{
    public const string RequestFileName = "ci-rework.json";
    public const string HeadFileName = "ci-sent-back-head.txt";

    /// <summary>The longest note kept, in characters.</summary>
    public const int NoteLimit = 3000;

    public static string? LastHead(string runFolder) =>
        File.Exists(Path.Combine(runFolder, HeadFileName)) ? File.ReadAllText(Path.Combine(runFolder, HeadFileName)).Trim() : null;

    public const string ChecksFileName = "ci-sent-back-checks.json";

    /// <summary>Who a check run is: its name and its address (the job or run URL), so a restart is another run of the same name.</summary>
    public static string CheckKey(TaskPullRequestCheck check) => $"{check.Name}\t{check.Url}";

    /// <summary>The check runs that sent the task back for <see cref="LastHead"/>, or null when none were stored (a request written by an older build, before check runs were stored).</summary>
    public static IReadOnlyList<TaskPullRequestCheck>? LastChecks(string runFolder)
    {
        var path = Path.Combine(runFolder, ChecksFileName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<List<TaskPullRequestCheck>>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public static void Write(string runFolder, string head, CiReworkRequest request, IReadOnlyList<TaskPullRequestCheck>? failed = null)
    {
        Directory.CreateDirectory(runFolder);
        File.WriteAllText(Path.Combine(runFolder, HeadFileName), head);
        File.WriteAllText(Path.Combine(runFolder, RequestFileName), JsonSerializer.Serialize(request));
        if (failed is not null)
        {
            File.WriteAllText(Path.Combine(runFolder, ChecksFileName), JsonSerializer.Serialize(failed));
        }
    }

    /// <summary>The open request of the run folder, or null.</summary>
    public static CiReworkRequest? Read(string runFolder)
    {
        var path = Path.Combine(runFolder, RequestFileName);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<CiReworkRequest>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    public static void Clear(string runFolder)
    {
        try
        {
            File.Delete(Path.Combine(runFolder, RequestFileName));
        }
        catch (IOException)
        {
            // The next read finds it again; the run still works in the same branch.
        }
    }

    /// <summary>
    /// The note for the agent: the failed checks and, from the CI log, the failing test names with their first message lines.
    /// Names come from <c>Failed &lt;name&gt;</c> lines of <c>dotnet test</c> (also behind a GitHub log prefix); the message is
    /// the lines after <c>Error Message:</c>.
    /// </summary>
    public static string Note(string pullRequestUrl, IReadOnlyList<TaskPullRequestCheck> failed, IReadOnlyList<string> logs)
    {
        var text = new StringBuilder();
        text.Append("The CI of the pull request ").Append(pullRequestUrl).Append(" failed. Failed checks: ")
            .Append(string.Join(", ", failed.Select(c => c.Name))).Append('.');
        foreach (var failure in logs.SelectMany(FailingTests).DistinctBy(f => f.Name).Take(20))
        {
            text.Append("\n- ").Append(failure.Name);
            if (failure.Message.Length > 0)
            {
                text.Append(": ").Append(failure.Message);
            }
        }

        var note = text.ToString();
        return note.Length > NoteLimit ? note[..NoteLimit] + "..." : note;
    }

    /// <summary>The note and the request for a pull request whose head has failed checks: the logs of up to three failed checks are read.</summary>
    public static async Task<(string Note, CiReworkRequest Request)> BuildAsync(ITaskPullRequestSource source, TaskPullRequest pr, CancellationToken ct)
    {
        var failed = pr.FailedChecks;
        var logs = new List<string>();
        foreach (var check in failed.Take(3))
        {
            if (await source.FailureLogAsync(check, ct).ConfigureAwait(false) is { } log)
            {
                logs.Add(log);
            }
        }

        var note = Note(pr.Url, failed, logs);
        return (note, new CiReworkRequest(pr.Head!, $"Fix the failed CI of the pull request in this branch. Do not open another pull request.\n- {note.ReplaceLineEndings("\n- ")}"));
    }

    private static readonly Regex Stamp = new(@"^\s*(?:[^\t]*\t)*\s*\d{4}-\d\d-\d\dT[\d:.]+Z\s?", RegexOptions.Compiled);

    /// <summary>The failing tests of a CI log: name and the first two lines of the message.</summary>
    public static IEnumerable<(string Name, string Message)> FailingTests(string log)
    {
        var lines = log.ReplaceLineEndings("\n").Split('\n').Select(l => Stamp.Replace(l, string.Empty).TrimEnd()).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].TrimStart();
            if (!line.StartsWith("Failed ", StringComparison.Ordinal) || line.Length <= 7)
            {
                continue;
            }

            var name = line[7..].Trim();
            var cut = name.IndexOf(" [", StringComparison.Ordinal);
            name = cut > 0 ? name[..cut] : name;
            var message = new List<string>();
            for (var j = i + 1; j < Math.Min(lines.Count, i + 8); j++)
            {
                if (!lines[j].Trim().StartsWith("Error Message:", StringComparison.Ordinal))
                {
                    continue;
                }

                message.AddRange(lines.Skip(j + 1).Take(2).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("Stack Trace:", StringComparison.Ordinal)));
                break;
            }

            yield return (name, string.Join(" ", message));
        }
    }
}
