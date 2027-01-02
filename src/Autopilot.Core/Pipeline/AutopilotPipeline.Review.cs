using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Diagnostics;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Investigate;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>
    /// One review round. For a delta attempt (<paramref name="delta"/>, ADR 0056) the reviewer gets only the part since
    /// the gated head, unless that part touches a risk path or a protected path; what it read is left in
    /// <see cref="DeltaRun.Read"/>. With nothing new since the gated head no reviewer runs and the earlier approval is the verdict.
    /// </summary>
    private async Task<ReviewResult?> ReviewAsync(WorkItem item, TriageResult triage, string baseCommit, string branch, string worktree, ProjectContext context, int round, CancellationToken ct, string depth = "standard", DeltaRun? delta = null, string? runFolder = null)
    {
        WorktreeSnapshot? snapshot = null;
        try
        {
            snapshot = await WorktreeSnapshot.TakeAsync(_git, worktree, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write($"{item.Id}: could not record the worktree before the review ({ex.Message})");
        }

        try
        {
            return await ReviewRoundAsync(item, triage, baseCommit, branch, worktree, context, round, ct, depth, delta, runFolder).ConfigureAwait(false);
        }
        finally
        {
            // A reviewer only reads: whatever it left in the worktree must not reach the next commit of the task.
            if (snapshot is not null)
            {
                try
                {
                    // Not the run's token: a cancelled review is cleaned up too.
                    var cleanup = await snapshot.RestoreAsync(CancellationToken.None).ConfigureAwait(false);
                    if (cleanup.Line is { } line)
                    {
                        Write($"{item.Id}: {(cleanup.Undone.Count + cleanup.Stayed.Count > 0 ? "the reviewer left changes in the worktree" : "the worktree was not cleaned after the review")}; {line}");
                    }
                }
                catch (Exception ex)
                {
                    Write($"{item.Id}: could not clean the worktree after the review ({ex.Message})");
                }
                finally
                {
                    snapshot.Dispose();
                }
            }
        }
    }

    private async Task<ReviewResult?> ReviewRoundAsync(WorkItem item, TriageResult triage, string baseCommit, string branch, string worktree, ProjectContext context, int round, CancellationToken ct, string depth, DeltaRun? delta, string? runFolder)
    {
        ReportStage(item.Id, Pool.PoolStages.Review(round));
        // From the second round on the reviewer sees the findings still open from earlier rounds, with their ids, and gives each a status.
        IReadOnlyList<Autopilot.Core.Review.ReviewRoundFinding> earlier = runFolder is null
            ? []
            : Autopilot.Core.Review.ReviewRoundHistory.OpenFindings(await Autopilot.Core.Review.ReviewRoundHistory.ReadAsync(runFolder, ct).ConfigureAwait(false));
        var earlierIds = earlier.Select(f => f.Id).ToList();
        string? prompt = null;
        if (delta is not null)
        {
            var head = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            var read = delta.Read = await DeltaScopeAsync(delta, baseCommit, head, ct).ConfigureAwait(false);
            if (read.FullReview)
            {
                Write($"{item.Id}: {read.Why}, so the reviewer reads the whole change");
            }
            else if (read.Files.Count == 0 && item.PersonNotes is { Count: > 0 })
            {
                // Nothing changed, but a person's points were not checked by the earlier approval: the reviewer reads the change.
                Write($"{item.Id}: a person sent this back, so the reviewer reads the whole change");
            }
            else if (read.Files.Count == 0)
            {
                Write($"{item.Id}: reviewer not needed: nothing of this task changed since the gated head {CommitId.Short(delta.Record.GatedHead, 12)}");
                return delta.Record.Approved[^1].Review;
            }
            else
            {
                Write($"{item.Id}: reviewer (only the part since the gated head {CommitId.Short(delta.Record.GatedHead, 12)}: {string.Join(", ", read.Files)})");
                var part = await _git.GetDiffAsync(delta.Record.GatedHead, head, read.Files, ct).ConfigureAwait(false);
                prompt = PromptLibrary.DeltaReviewerPrompt(item, triage, part, CommitId.Short(delta.Record.GatedHead, 12), delta.Reason, read.Files, context, depth);
            }
        }

        var partOnly = prompt is not null;
        if (prompt is null)
        {
            // From round 2 on the reviewer reads only the fix made since the head the previous round read (ADR 0153).
            var reviewedHead = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            var previousHead = runFolder is null ? null : await Autopilot.Core.Review.ReviewedHead.ReadAsync(runFolder, ct).ConfigureAwait(false);
            string? fixSince = null;
            string diff;
            if (previousHead is not null && previousHead != reviewedHead && await _git.TryGetCommitAsync(previousHead, ct).ConfigureAwait(false) is not null)
            {
                diff = await _git.GetDiffAsync(previousHead, reviewedHead, ct).ConfigureAwait(false);
                fixSince = CommitId.Short(previousHead, 12);
            }
            else
            {
                diff = await _git.GetDiffAsync(baseCommit, branch, ct).ConfigureAwait(false);
            }

            Write(fixSince is null ? $"{item.Id}: reviewer" : $"{item.Id}: reviewer (only the fix since {fixSince})");
            prompt = PromptLibrary.ReviewerPrompt(item, triage, diff, context, depth, earlier, fixSince, _config.WritablePaths);
            if (runFolder is not null)
            {
                await Autopilot.Core.Review.ReviewedHead.WriteAsync(runFolder, reviewedHead, ct).ConfigureAwait(false);
            }
        }

        var seen = _reviewKeys.GetOrAdd(item.Id, _ => new HashSet<string>(StringComparer.Ordinal));
        var run = await RunAgentAsync(item.Id, AgentRole.Reviewer, worktree, prompt, [], ct, round: round, images: item.Images).ConfigureAwait(false);
        // A delta review does not judge the acceptance tests again: their statuses are the earlier review's, unless it gave its own.
        ReviewResult? Whole(ReviewResult? given) => DemoteOutOfScope(item.Id, triage, partOnly && given is not null
            ? given with { AcceptanceTestResults = MergeAcceptance(delta!.Record.Approved[^1].Review.AcceptanceTestResults, given.AcceptanceTestResults) }
            : given);
        if (OutputParser.TryParseReview(run, out var review, out var error, seen, earlierIds))
        {
            return Whole(review);
        }

        // The answer did not match the schema (a finding as plain text, an unknown severity): ask once more, then give up.
        // No verdict is not an approval: the gate rejects a change without one.
        if (!run.Succeeded)
        {
            return null;
        }

        Write($"{item.Id}: the reviewer's answer was not valid ({error}), asking once more");
        var again = await RunAgentAsync(item.Id, AgentRole.Reviewer, worktree,
            $"{prompt}\n\nYour previous answer was rejected: {error}. Answer again with the JSON object the schema asks for, every finding with severity, file, line, text, scenario or ruleId, and fix.",
            [], ct, round: round, images: item.Images).ConfigureAwait(false);
        return OutputParser.TryParseReview(again, out review, out _, seen, earlierIds) ? Whole(review) : null;
    }

    /// <summary>
    /// Turns a reviewer finding the fix round cannot act on (a file outside the writable and task paths, not security, not a
    /// protected path) into a note, so it cannot reject the run: a person reads it from the review output.
    /// </summary>
    private ReviewResult? DemoteOutOfScope(string id, TriageResult triage, ReviewResult? review)
    {
        if (review is null)
        {
            return null;
        }

        var demoted = Autopilot.Core.Review.OutOfScopeFindings.Apply(review, _config.WritablePaths, triage.TaskPaths, BlockedPaths());
        var moved = review.Findings.Count - demoted.Findings.Count;
        // A finding on a blocked path cannot be fixed by the fix round either; it is kept for a person (ADR 0208).
        demoted = Autopilot.Core.Review.OutOfScopeFindings.ApplyBlocked(demoted, BlockedPaths());
        if (moved > 0)
        {
            Write($"{id}: {moved} reviewer finding(s) outside the writable paths became notes for a person; the fix round cannot write there");
        }

        return demoted;
    }

    // Keys of the findings kept in earlier review rounds of a task, so a finding that comes again is merged (ReviewFindingFilter).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> _reviewKeys = new(StringComparer.Ordinal);

    /// <summary>The file in the run folder that holds the second opinion.</summary>
    public const string SecondOpinionFileName = "second-opinion.json";

    /// <summary>
    /// The optional second opinion (<see cref="SecondOpinionConfig"/>): a read-only agent on a different model reads the diff and lists
    /// findings with cited lines. It runs once per run, and once more when the reviewer approved a change made after it (ADR 0339), only when it is enabled and the task's triage risk is at least the configured one.
    /// It is advice: the result goes to the draft and to <c>second-opinion.json</c>, never to the verdict. A failed call or an unreadable answer is recorded as a not-run second opinion with its reason (ADR 0247); no other model takes its place.
    /// </summary>
    private async Task RunSecondOpinionAsync(StepRun run, CancellationToken ct)
    {
        var setting = _config.SecondOpinion;
        if (setting is not { Enabled: true } || string.IsNullOrWhiteSpace(setting.Model) || run.SecondOpinion is not null || run.Triage.Risk < setting.MinRisk)
        {
            return;
        }

        var id = run.Id;
        var model = setting.Model.Trim();
        try
        {
            ReportStage(id, Pool.PoolStages.Review(run.ReviewRound));
            Write($"{id}: second opinion ({model}), risk {run.Triage.Risk}");
            var diff = await _git.GetDiffAsync(run.BaseCommit, run.Branch, ct).ConfigureAwait(false);
            var readOnly = new RoleConfig { MaxToolCalls = RoleConfig.ReviewerDefault.MaxToolCalls, AllowedTools = ["Read", "Grep", "Glob"], TimeoutMinutes = _config.Roles.Reviewer.TimeoutMinutes };
            var overrides = new AgentOverrides("secondopinion", model, PromptLibrary.SecondOpinionSystemPrompt(), PromptLibrary.SecondOpinionSchema(), readOnly);
            var result = await RunAgentOnceAsync(id, AgentRole.Reviewer, run.Worktree, PromptLibrary.SecondOpinionPrompt(run.Item, run.Triage, diff), [], ct,
                Runs.AgentRunRoles.SecondOpinion, run.ReviewRound, null, null, false, null, overrides).ConfigureAwait(false);
            if (!OutputParser.TryParseSecondOpinion(result, model, out var opinion, out var error))
            {
                var limited = Evals.UsageLimit.IsUsageLimit(result.Error) || Evals.UsageLimit.IsUsageLimit(result.ResultText);
                var reason = limited ? "the usage limit is reached" : result.Succeeded ? "the output could not be parsed: " + error : error;
                var retryAt = limited ? Evals.UsageLimit.ParseResetTime(result.Error ?? result.ResultText, Options.Clock ?? TimeProvider.System) : null;
                await RecordNotRunAsync(run, model, reason, limited, retryAt, ct).ConfigureAwait(false);
                return;
            }

            run.SecondOpinion = opinion;
            run.SecondOpinionNotRun = null;
            await File.WriteAllTextAsync(Path.Combine(run.RunFolder, SecondOpinionFileName),
                System.Text.Json.JsonSerializer.Serialize(opinion, ConfigLoader.JsonOptions), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordNotRunAsync(run, model, ex.Message, Evals.UsageLimit.IsUsageLimit(ex.Message), null, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The longest the gate waits for a usage limit to reset before the one retry of the second opinion.</summary>
    private static readonly TimeSpan SecondOpinionMaxWait = TimeSpan.FromHours(6);

    /// <summary>How long to wait when a usage limit named no reset time.</summary>
    private static readonly TimeSpan SecondOpinionUnknownReset = TimeSpan.FromMinutes(30);

    private async Task RecordNotRunAsync(StepRun run, string model, string reason, bool usageLimit, DateTimeOffset? retryAt, CancellationToken ct)
    {
        var notRun = new SecondOpinionNotRun(model, reason, usageLimit, retryAt);
        run.SecondOpinionNotRun = notRun;
        Write($"{run.Id}: {notRun.Line}");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(run.RunFolder, SecondOpinionFileName),
                System.Text.Json.JsonSerializer.Serialize(new { notRun = true, model, reason, usageLimit, retryAt }, ConfigLoader.JsonOptions), ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            Write($"{run.Id}: second-opinion.json could not be written: {ex.Message}");
        }
    }

    /// <summary>
    /// After a usage limit the second opinion is retried once, after the limit's reset time (ADR 0247). Any other reason is not retried.
    /// A limit that resets later than <see cref="SecondOpinionMaxWait"/> is not waited for; the pull request then says not run.
    /// </summary>
    private async Task RetrySecondOpinionAsync(StepRun run, CancellationToken ct)
    {
        if (run.SecondOpinionNotRun is not { UsageLimit: true } notRun || run.SecondOpinionRetried)
        {
            return;
        }

        var clock = Options.Clock ?? TimeProvider.System;
        var wait = notRun.RetryAt is { } at ? at - clock.GetUtcNow() : SecondOpinionUnknownReset;
        if (wait > SecondOpinionMaxWait)
        {
            Write($"{run.Id}: second opinion not retried: the usage limit resets in more than {SecondOpinionMaxWait.TotalHours:0} hours");
            return;
        }

        run.SecondOpinionRetried = true;
        if (wait > TimeSpan.Zero)
        {
            Write($"{run.Id}: second opinion waits {wait.TotalMinutes:0} minutes for the usage limit to reset, then runs once more");
            await (Options.SecondOpinionWait?.Invoke(wait, ct) ?? Task.Delay(wait, clock, ct)).ConfigureAwait(false);
        }

        await RunSecondOpinionAsync(run, ct).ConfigureAwait(false);
    }
}
