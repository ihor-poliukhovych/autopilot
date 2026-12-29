using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;

using Autopilot.Core.Git;

namespace Autopilot.Core.Local;

/// <summary>
/// Publishes a passed change as a local bundle in <c>.autopilot/out/runs/&lt;id&gt;/</c>: the patch,
/// the gate result, the evidence and a pull request description. Nothing leaves the machine.
/// </summary>
public sealed class LocalPublisher(string projectRoot, string? dataFolder = null) : IPublisher
{
    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        if (BlockingResults(request.Evidence) is { Count: > 0 } blocking)
        {
            return new PublishResult(false, string.Empty,
                "Not published as done: " + string.Join("; ", blocking.Select(r => $"{AtResult.StatusText(r.Status)}: {r.AcceptanceTest}")));
        }

        try
        {
            var folder = ProjectPaths.RunFolder(projectRoot, request.WorkItem.Id, dataFolder);
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, "change.patch"), request.Diff, ct).ConfigureAwait(false);
            var gateJson = request.Report?.ToJson() ?? JsonSerializer.Serialize(request.Decision, ConfigLoader.JsonOptions);
            await File.WriteAllTextAsync(Path.Combine(folder, GateReport.FileName), gateJson, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(folder, "evidence.json"), JsonSerializer.Serialize(request.Evidence, ConfigLoader.JsonOptions), ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(folder, "PULL_REQUEST.md"), PullRequestText(request, folder), ct).ConfigureAwait(false);
            return new PublishResult(true, folder, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PublishResult(false, string.Empty, ex.Message);
        }
    }

    /// <summary>Heading of the triage agent's acceptance criteria, kept apart from the work item's own text.</summary>
    public const string AcceptanceTestsHeading = "Acceptance tests";

    public const string AcceptanceCriteriaHeading = "Acceptance criteria from triage";

    /// <summary>Heading of the per-AT result list.</summary>
    public const string AcceptanceTestResultsHeading = "Acceptance test results";

    /// <summary>The status line of a task with a manual AT left.</summary>
    public const string DoneNeedsCheck = "done, needs your check";

    /// <summary>The results that stop a task from being published as done: failed and not-covered.</summary>
    public static IReadOnlyList<AtResult> BlockingResults(Evidence evidence) =>
        // A test a recorded answer proposes to remove waits in the Inbox for a confirmation (ADR 0257): it does not hold the change back.
        Tasks.AcceptanceRemoval.WithoutProposed(evidence.AcceptanceTestResults, evidence.Triage).Where(r => r.Status is AtStatus.Failed or AtStatus.NotCovered).ToList();

    /// <summary>Who merges. <c>merge.by</c> accepts only "human" (config check), so the draft always says so.</summary>
    public const string MergedByLine = "- Merged by: a person";

    /// <summary>The draft text. With <paramref name="runFolder"/> the proof images are stored in its <c>proof</c> folder; without it they are only named.</summary>
    public static string PullRequestText(PublishRequest request, string? runFolder = null)
    {
        var item = request.WorkItem;
        var evidence = request.Evidence;
        var results = evidence.AcceptanceTestResults ?? [];
        var hasManual = results.Any(r => r.Status == AtStatus.Manual);
        var text = new StringBuilder();
        text.AppendLine($"# {request.Title ?? item.Title}");
        text.AppendLine();
        text.AppendLine(hasManual
            ? $"**Status: {DoneNeedsCheck}.** Some acceptance tests could not be automated; a person must check them (listed below). This is a draft. Autopilot never merges; review the change and merge it yourself if it is right."
            : "**Status: waiting for a person.** This is a draft. Autopilot never merges; review the change and merge it yourself if it is right.");
        text.AppendLine();
        text.AppendLine($"- Work item: {item.Id}");
        text.AppendLine($"- Branch: `{request.BranchName}`");
        text.AppendLine($"- Patch: `change.patch` in this folder");
        text.AppendLine(MergedByLine);
        text.AppendLine();

        text.Append(ReviewGuide.Render(request.Diff, request.Decision, evidence, request.ReviewGuideWording, request.RiskPaths, request.TestPaths));

        text.AppendLine("## Work item");
        text.AppendLine();
        text.AppendLine(string.IsNullOrWhiteSpace(item.Body) ? "(no description)" : item.Body);
        text.AppendLine();
        if (evidence.Triage is { AcceptanceTests.Count: > 0 } given)
        {
            text.AppendLine($"## {AcceptanceTestsHeading}");
            text.AppendLine();
            text.AppendLine("Written by a person; kept as given.");
            text.AppendLine();
            foreach (var test in given.AcceptanceTests)
            {
                text.AppendLine($"- {test}");
            }

            text.AppendLine();
        }

        if (results.Count > 0)
        {
            text.AppendLine($"## {AcceptanceTestResultsHeading}");
            text.AppendLine();
            foreach (var result in results)
            {
                var label = result.Status == AtStatus.Manual ? "reason" : "test";
                var detail = string.IsNullOrWhiteSpace(result.Detail) ? string.Empty : $" ({label}: {result.Detail})";
                text.AppendLine($"- [{AtResult.StatusText(result.Status)}] {result.AcceptanceTest}{detail}");
            }

            if (hasManual)
            {
                text.AppendLine();
                text.AppendLine("Needs your check:");
                foreach (var result in results.Where(r => r.Status == AtStatus.Manual))
                {
                    text.AppendLine($"- {result.AcceptanceTest}");
                }
            }

            text.AppendLine();
        }

        if (evidence.Triage is { AcceptanceCriteria.Count: > 0 } triage)
        {
            text.AppendLine($"## {AcceptanceCriteriaHeading}");
            text.AppendLine();
            text.AppendLine("Written by the triage agent from the work item; the change was checked against these.");
            text.AppendLine();
            foreach (var criterion in triage.AcceptanceCriteria)
            {
                text.AppendLine($"- {criterion}");
            }

            text.AppendLine();
        }

        text.AppendLine("## Summary");
        text.AppendLine();
        text.AppendLine(evidence.SelfReview?.Summary ?? "(the implementer gave no summary)");
        text.AppendLine();

        text.AppendLine("## Tests that prove it");
        text.AppendLine();
        AppendList(text, evidence.SelfReview?.TestsThatProveIt);
        if (evidence.SelfReview is { Doubts.Count: > 0 } selfReview)
        {
            text.AppendLine("## What the implementer is unsure about");
            text.AppendLine();
            AppendList(text, selfReview.Doubts);
        }

        text.AppendLine("## Reviewer verdict");
        text.AppendLine();
        text.AppendLine(evidence.Review is null
            ? "(no review)"
            : evidence.Review.Verdict == ReviewVerdict.Approve ? "approve" : "request-changes");
        text.AppendLine();
        if (evidence.Review is { Findings.Count: > 0 } review)
        {
            AppendList(text, review.Findings);
        }

        // ADR 0246: the two ratings, each with its reason.
        text.AppendLine("## Win and shipping risk");
        text.AppendLine();
        text.AppendLine($"- Win: {RatingLine(evidence.Review?.Win)}");
        text.AppendLine($"- Shipping risk: {RatingLine(evidence.Review?.ShippingRisk)}");
        text.AppendLine();

        if (evidence.Review is { Notes.Count: > 0 } noted)
        {
            text.AppendLine("### Reviewer notes (not blocking)");
            text.AppendLine();
            AppendList(text, noted.Notes!);
        }

        if (evidence.Review is { PreExisting.Count: > 0 } older)
        {
            text.AppendLine("### Pre-existing problems (not blocking)");
            text.AppendLine();
            AppendList(text, older.PreExisting!);
        }

        if (evidence.Review is { Dropped.Count: > 0 } withDropped)
        {
            text.AppendLine("### Reviewer findings dropped by code (not posted)");
            text.AppendLine();
            text.AppendLine("Kept for measurement. They had no evidence, were style-only or speculative, repeated another finding, or went over the limit of 5 per round. The verdict above is the reviewer's own.");
            text.AppendLine();
            AppendList(text, withDropped.Dropped!.Select(d => $"{d.Finding} (dropped: {d.Reason})").ToList());
        }

        if (evidence.Delta is { } delta)
        {
            AppendReviewRounds(text, evidence, delta);
        }

        text.Append(ProofSection.Render(evidence, runFolder));

        if (evidence.SecondOpinion is { } second)
        {
            text.AppendLine("## Second opinion (advice only)");
            text.AppendLine();
            text.AppendLine($"Read by a second reviewer on the model `{second.Model}`. It is advice: it did not change the verdict above and it did not touch any file.");
            text.AppendLine();
            if (second.Findings.Count == 0)
            {
                text.AppendLine("It found nothing to report.");
                text.AppendLine();
            }
            else
            {
                AppendList(text, second.Findings.Select(f => $"`{f.File}:{f.Line}`: {f.Text}"
                    + (string.IsNullOrWhiteSpace(f.Scenario) ? string.Empty : $" Fails when: {f.Scenario}")
                    + (string.IsNullOrWhiteSpace(f.RuleId) ? string.Empty : $" Rule: {f.RuleId}.")
                    + (string.IsNullOrWhiteSpace(f.Fix) ? string.Empty : $" Fix: {f.Fix}")).ToList());
            }

            const string NotAnswered = "not answered";
            text.AppendLine($"- Meaningful win? {(string.IsNullOrWhiteSpace(second.MeaningfulWin) ? NotAnswered : second.MeaningfulWin)}");
            text.AppendLine($"- Risk of merging now? {(string.IsNullOrWhiteSpace(second.MergeRisk) ? NotAnswered : second.MergeRisk)}");
            text.AppendLine($"- More complexity than it is worth? {(string.IsNullOrWhiteSpace(second.Complexity) ? NotAnswered : second.Complexity)}");
            text.AppendLine();
        }

        if (evidence.SecondOpinionNotRun is { } notRun)
        {
            text.AppendLine("## Second opinion (advice only)");
            text.AppendLine();
            text.AppendLine($"**{notRun.Line}** (model `{notRun.Model}`). It was required for this task and did not run, so a person reads the change without it; auto-merge is held.");
            text.AppendLine();
        }

        text.AppendLine("## Gate result");
        text.AppendLine();
        text.AppendLine(request.Decision.Outcome == GateOutcome.Passed ? "Passed." : "Rejected.");
        foreach (var finding in request.Decision.Findings)
        {
            text.AppendLine($"- [{finding.RuleId}] {finding.Message}{(finding.HighRisk ? " (high risk)" : string.Empty)}");
        }

        foreach (var warning in request.Decision.Warnings)
        {
            text.AppendLine($"- Warning [{warning.RuleId}] {warning.Message}");
        }

        if (evidence.TargetWarning is { } target)
        {
            text.AppendLine($"- Warning: {target}");
        }

        text.AppendLine();
        if (request.Report is { } report)
        {
            text.AppendLine("## Gate facts");
            text.AppendLine();
            text.AppendLine("Collected by the gate itself on clean checkouts; full facts in `gate.json`.");
            text.AppendLine();
            text.Append(report.FactsTable());
        }

        if (Evals.LabNote.Line(request.Diff) is { } lab)
        {
            text.AppendLine("## Lab");
            text.AppendLine();
            text.AppendLine(lab);
            text.AppendLine();
        }

        text.AppendLine("## Waiting for a person");
        text.AppendLine();
        text.AppendLine($"To take the change: `git merge {request.BranchName}` on your base branch after reviewing it, or open a pull request from the branch.");
        return text.ToString();
    }

    /// <summary>One rating as text: the level and its reason, or "not rated".</summary>
    public static string RatingLine(ChangeRating? rating) =>
        rating is null ? "not rated" : string.IsNullOrWhiteSpace(rating.Reason) ? rating.Level : $"{rating.Level}. {rating.Reason}";

    /// <summary>Heading of the review history of a delta attempt (ADR 0056).</summary>
    public const string ReviewRoundsHeading = "Review rounds";

    // Which part was reviewed in which round: the rounds approved before, then what the review of this run read.
    private static void AppendReviewRounds(StringBuilder text, Evidence evidence, Pipeline.DeltaEvidence delta)
    {
        static string Files(IReadOnlyList<string>? files) => files is { Count: > 0 } ? string.Join(", ", files.Select(f => $"`{f}`")) : "(no file)";
        static string Verdict(ReviewResult? review) => review is null ? "no verdict" : review.Verdict == ReviewVerdict.Approve ? "approve" : "request-changes";

        text.AppendLine($"## {ReviewRoundsHeading}");
        text.AppendLine();
        text.AppendLine($"This change passed review and the gate before, at `{CommitId.Short(delta.GatedHead, 12)}`. After that, {delta.Reason}. The approval of the earlier part stays valid; the verdict above is the one of this round.");
        text.AppendLine();
        foreach (var round in delta.Earlier)
        {
            text.AppendLine(round.Since is null
                ? $"- Round {round.Round}: {Verdict(round.Review)}. The reviewer read the whole change at `{CommitId.Short(round.Head, 12)}`."
                : $"- Round {round.Round}: {Verdict(round.Review)}. The reviewer read only the part since `{CommitId.Short(round.Since, 12)}`, in {Files(round.Files)}.");
        }

        text.AppendLine(delta.FullReview
            ? $"- This round: {Verdict(evidence.Review)}. The reviewer read the whole change again, because {delta.Why ?? "the new part needs it"}."
            : delta.Files.Count == 0
                ? $"- This round: no reviewer ran, because nothing of this task changed since `{CommitId.Short(delta.GatedHead, 12)}`."
                : $"- This round: {Verdict(evidence.Review)}. The reviewer read only the part since `{CommitId.Short(delta.GatedHead, 12)}`, in {Files(delta.Files)}.");
        text.AppendLine();
    }

    private static void AppendList(StringBuilder text, IReadOnlyList<string>? items)
    {
        if (items is null || items.Count == 0)
        {
            text.AppendLine("(none)");
        }
        else
        {
            foreach (var entry in items)
            {
                text.AppendLine($"- {entry}");
            }
        }

        text.AppendLine();
    }
}
