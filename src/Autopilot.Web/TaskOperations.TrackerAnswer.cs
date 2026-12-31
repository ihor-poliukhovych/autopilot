using Autopilot.Core.Jobs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

public sealed partial class TaskOperations
{
    /// <summary>The service over the workspace copies of a tracker project's items; null for a project that keeps its tasks here.</summary>
    private static LocalTaskService? TrackerCopies(ProjectScope scope) =>
        scope.LocalTasks is null && !scope.LegacyTaskFiles && scope.Project.TaskSource != ProjectRegistry.LocalSource
            ? new LocalTaskService(scope.Workspace, scope.Project.Key)
            : null;

    /// <summary>True when the answer of the Inbox can be recorded for this tracker item: Autopilot keeps a copy of it.</summary>
    private static bool CanAnswerTracker(ProjectScope scope, string id) =>
        TrackerCopies(scope) is { } copies && copies.FindByExternalId(id) is not null;

    /// <summary>
    /// An answer given in the Inbox to a tracker item's question: the same local answer <c>autopilot task comment</c> records
    /// on the copy, then a triage that stores its result in Autopilot only. The tracker is written to only when <paramref name="postToTracker"/>
    /// is set (Azure DevOps), by the existing <c>ado workitem comment</c> command.
    /// </summary>
    private async Task<AnswerContinueView> AnswerTrackerAsync(ProjectScope scope, LocalTaskService copies, int number, string answer, bool postToTracker, CancellationToken ct)
    {
        var id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var copy = copies.FindByExternalId(id) ?? throw new NotFoundException($"Autopilot has no copy of item {id} yet. Wait for the next sync.");
        TriageAnswer.Record(copies, copy.Number, answer, Author(), trackerCopy: true);
        string? note = null;
        if (postToTracker)
        {
            if (scope.Project.TaskSource != ProjectRegistry.AzureDevOpsSource)
            {
                throw new ConflictException("Posting the answer to the tracker works for Azure DevOps only.");
            }

            options.Launcher.Launch(options.Program.File,
                [.. options.Program.Arguments, "ado", "workitem", "comment", id, "--text", TriageAnswer.TrackerHtml(answer), "--yes", "--project", scope.Project.Key, "--workspace", scope.Workspace.Root],
                JobDefaults.WorkingDirectory(scope.Workspace));
        }

        JobRecord? job = null;
        try { job = StartTriage(scope, id, recordLocal: true); }
        catch (ConflictException e) { note = e.Message; }
        return new AnswerContinueView(await DetailAsync(scope, number, ct).ConfigureAwait(false), true, job, note);
    }

    /// <summary>When the newest answer comment was written on the task (a local task or the copy of a tracker item), or null.</summary>
    private static DateTimeOffset? AnswerTime(ProjectScope scope, string id)
    {
        LocalTaskService? tasks = TrackerCopies(scope);
        int? number = null;
        if (tasks is not null)
        {
            number = tasks.FindByExternalId(id)?.Number;
        }
        else if (scope.LocalTasks is { } local && LocalTaskService.TryParseNumber(id, out var n))
        {
            tasks = local;
            number = n;
        }

        if (tasks is null || number is not { } num || tasks.Show(num) is not { } detail)
        {
            return null;
        }

        return detail.Comments.Where(c => c.Body.StartsWith(EarlierAnswers.AnswerPrefix, StringComparison.Ordinal))
            .Select(c => (DateTimeOffset?)c.CreatedAt).Max();
    }

    /// <summary>True when a person answered the open question of the tracker item after triage asked it: the card waits for the new triage, not for a person.</summary>
    private static bool TrackerAnswered(ProjectScope scope, string id, DateTimeOffset triagedAt)
    {
        if (TrackerCopies(scope) is not { } copies || copies.FindByExternalId(id) is not { } copy || copies.Show(copy.Number) is not { } detail)
        {
            return false;
        }

        return detail.Comments.Any(c => c.CreatedAt >= triagedAt && c.Body.StartsWith(EarlierAnswers.AnswerPrefix, StringComparison.Ordinal));
    }
}
