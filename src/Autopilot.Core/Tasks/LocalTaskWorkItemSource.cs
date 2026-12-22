using System.Globalization;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tasks;

/// <summary>
/// The workspace tasks of a project as a work item source, so triage, implement, the pool and
/// <c>list</c> read them like any other source. The id of an item is the task number.
/// The triage result is stored as before (<see cref="TriageStore"/>) and also appended to the task's history.
/// </summary>
public sealed class LocalTaskWorkItemSource(LocalTaskService tasks, TriageStore triage) : IWorkItemSource
{
    public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<WorkItem>>(tasks.List().Select(ToItemWithImages).ToList());

    public Task<WorkItem?> GetAsync(string id, CancellationToken ct) =>
        Task.FromResult(LocalTaskService.TryParseNumber(id, out var number) && tasks.Get(number) is { } task ? ToItemWithImages(task) : null);

    public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => RecordAsync(id, result, writeBack: true, ct);

    /// <summary>
    /// Stores the triage record and its history line, and records no <c>triaged</c> event, so the tracker write-back has nothing to
    /// write (<c>autopilot triage --record local</c>). The history line says the answer was local.
    /// </summary>
    public Task RecordTriageLocalAsync(string id, TriageResult result, CancellationToken ct) => RecordAsync(id, result, writeBack: false, ct);

    private async Task RecordAsync(string id, TriageResult result, bool writeBack, CancellationToken ct)
    {
        var item = await GetAsync(id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"There is no task {id}.");
        await triage.SaveAsync(item, result, ct).ConfigureAwait(false);
        tasks.AppendHistory(int.Parse(item.Id, CultureInfo.InvariantCulture), LocalTaskService.HistoryKind.Triage,
            $"Triage: {TriageStore.Label(result.Label)} ({result.Risk.ToString().ToLowerInvariant()} risk){(writeBack ? string.Empty : ", recorded locally from a local answer: nothing was written to the tracker")}.", result.Reason);
        if (!writeBack)
        {
            return;
        }

        var verdict = TriageStore.Label(result.Label);
        var risk = result.Risk.ToString().ToLowerInvariant();
        var textHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(item.Title + '\n' + item.Body)))[..16];

        // The event carries what a person reads on the tracker item (ADR 0137). A changed result is a new event, so a changed comment is
        // written once; the same result for the same task text is not recorded again.
        var (understanding, plan, testing) = Autopilot.Core.Sync.TriagedComment.Summarize(result);
        var asksOptions = result.Label == TriageLabel.NeedsHuman && result.Options is { Count: >= 2 };
        tasks.Events.Record(Autopilot.Core.Sync.TaskEventNames.Triaged, int.Parse(item.Id, CultureInfo.InvariantCulture),
            $"{verdict}|{textHash}|{Autopilot.Core.Sync.TriagedComment.ContentHash(result)}",
            e => e with
            {
                Verdict = verdict,
                Risk = risk,
                Reason = result.Reason,
                Understanding = understanding,
                DetailedDescription = result.DetailedDescription,
                Plan = plan.Count == 0 ? null : plan,
                Testing = testing.Count == 0 ? null : testing,
                Acceptance = result.AcceptanceCriteria.Count == 0 ? null : result.AcceptanceCriteria,
                Options = asksOptions ? result.Options : null,
                Recommended = asksOptions ? result.Recommended : null,
            });
    }

    private WorkItem ToItemWithImages(LocalTask task) => ToItem(task) with { Images = tasks.Attachments.ImagesIn(task.Body) };

    public static WorkItem ToItem(LocalTask task) => new(task.Id, task.Title, task.Body, task.Labels, task.ExternalUrl, task.State);
}

/// <summary>
/// Appends the gate verdict and the draft location to the task's history after the inner publisher ran.
/// Only items whose id is a task number are recorded.
/// </summary>
public sealed class TaskHistoryPublisher(IPublisher inner, LocalTaskService tasks) : IPublisher
{
    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        var result = await inner.PublishAsync(request, ct).ConfigureAwait(false);
        if (result.Succeeded && request.Evidence.Review is { } review)
        {
            // Stored for every publisher (local, GitHub, Azure DevOps), so the task page, Inbox and Pool page show the ratings (ADR 0246).
            new PullRequests.ChangeRatingStore(tasks.Workspace.ProjectFolder(tasks.ProjectKey)).Set(request.WorkItem.Id, new ChangeRatings(review.Win, review.ShippingRisk));
        }

        if (LocalTaskService.TryParseNumber(request.WorkItem.Id, out var number) && tasks.Get(number) is not null)
        {
            var findings = request.Decision.Findings.Select(f => $"- {f.RuleId}: {f.Message}");
            tasks.AppendHistory(number, LocalTaskService.HistoryKind.Gate, $"Gate: {request.Decision.Outcome}.", string.Join('\n', findings));
            if (result.Succeeded)
            {
                tasks.AppendHistory(number, LocalTaskService.HistoryKind.Draft, $"Draft on branch {result.BranchName ?? request.BranchName}.", result.Location);
            }
        }

        return result;
    }
}

/// <summary>
/// Stores the auto-merge decision of the final publish result (ADR 0235) and notes it in the task's history. It wraps the
/// composed publisher (local, then GitHub), because only that result carries the decision.
/// </summary>
public sealed class AutoMergeRecordingPublisher(IPublisher inner, LocalTaskService tasks) : IPublisher
{
    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        var result = await inner.PublishAsync(request, ct).ConfigureAwait(false);
        if (result.Succeeded && result.AutoMerge is { } autoMerge)
        {
            new PullRequests.AutoMergeStore(tasks.Workspace.ProjectFolder(tasks.ProjectKey)).Set(request.WorkItem.Id, autoMerge);
            if (LocalTaskService.TryParseNumber(request.WorkItem.Id, out var number) && tasks.Get(number) is not null)
            {
                tasks.AppendHistory(number, LocalTaskService.HistoryKind.Draft, autoMerge.On ? "Auto-merge on." : "Auto-merge off for this change.", autoMerge.Reason);
            }
        }

        return result;
    }
}
