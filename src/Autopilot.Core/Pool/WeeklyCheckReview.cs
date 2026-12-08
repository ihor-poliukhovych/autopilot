using System.Text.RegularExpressions;
using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>
/// A task whose latest comment is a <c>Weekly check:</c> of the stale-triage schedule. <paramref name="Evidence"/> is what code
/// found for the group (children, a commit in main, the other open task); null when the evidence is missing, and then
/// <paramref name="Missing"/> says what.
/// </summary>
public sealed record WeeklyCheckItem(string Id, string Title, string Group, string Comment, IReadOnlyList<string> Labels, string? Evidence, string? Missing);

/// <summary>
/// Autopilot mode: the master closes the junk the weekly check (<c>stale-triage</c>, ADR 0055: a scheduled run cannot close)
/// found. Only the groups <c>split</c>, <c>done</c> and <c>duplicate</c> are acted on; <c>blocked</c>, <c>stale-draft</c> and
/// <c>keep</c> are left alone. Code collects the evidence (split children exist, the named commit is in main, the other task is
/// open); without it the task is kept and a comment says why. With it, one master run confirms and the task is closed. Never
/// a task with the label <c>person</c>, one in the pool or running, or one with an unmerged task branch (an open pull request
/// may exist). One decision per task, a <see cref="DecisionKinds.WeeklyCheck"/> with a reason; a person can undo it (the task is
/// reopened, and it is not decided again). Counts against the decision window and the budget.
/// </summary>
public sealed class WeeklyCheckReview(PoolStateStore state, PoolService pool, IPoolTasks tasks, Func<PoolConfig> config, TimeProvider clock, IPoolMaster master)
{
    public static readonly IReadOnlyList<string> Options = ["Close the task.", "Keep the task open."];

    public const string ClosedAnswer = "Closed the task.";

    public const string KeptAnswer = "Kept the task open.";

    private const string Prefix = "Weekly check:";

    private static readonly string[] Acted = ["split", "done", "duplicate"];

    /// <summary>The group word after "Weekly check:" of a comment, lower case; null when it is no weekly check.</summary>
    public static string? GroupOf(string comment)
    {
        var text = (comment ?? string.Empty).TrimStart();
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var m = Regex.Match(text[Prefix.Length..], @"[A-Za-z-]+");
        return m.Success ? m.Value.ToLowerInvariant() : null;
    }

    public async Task<IReadOnlyList<PoolDecision>> RunAsync(Func<string?, string, string?> reserve, PoolDecisionLimit decisionLimit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reserve);
        ArgumentNullException.ThrowIfNull(decisionLimit);
        var settings = config();
        var resolved = PoolSettingsResolver.Resolve(settings, state.Override(), state.AutopilotMode());
        if (resolved.AnswerHumanQuestions?.Value != true)
        {
            return [];
        }

        var made = new List<PoolDecision>();
        foreach (var item in await tasks.WeeklyChecksAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (!Acted.Contains(item.Group) || item.Labels.Contains(ProcessImprovementReview.PersonLabel, StringComparer.OrdinalIgnoreCase)
                || pool.List().Any(p => p.WorkItemId == item.Id) || SelfAnsweredAudit.IsRunning(state, item.Id)
                || state.Decisions().Any(d => d.Kind == DecisionKinds.WeeklyCheck && d.WorkItemId == item.Id))
            {
                continue;
            }

            var question = $"Weekly check ({item.Group}): {item.Title}";
            if (item.Evidence is null)
            {
                // Code found no evidence: keep the task and say why. No master run, so nothing counts against the window.
                var why = item.Missing ?? "The evidence the weekly check names is not there.";
                await tasks.CommentAsync(item.Id, $"Kept open by the pool master: {why}", ct).ConfigureAwait(false);
                made.Add(state.AddDecision(item.Id, DecisionKinds.WeeklyCheck, question, KeptAnswer, why, null, clock.GetUtcNow()));
                continue;
            }

            if (!decisionLimit.TryReserve())
            {
                break;
            }

            if (reserve(item.Id, "master") is not null)
            {
                decisionLimit.Unused();
                break;
            }

            var text = $"{item.Comment}\n\nEvidence found by code: {item.Evidence}";
            var answer = await master.DecideAsync(new MasterQuestion(item.Id, item.Title, text, "Does this evidence show the task can be closed?", Options), ct).ConfigureAwait(false);
            if (answer.NoAnswer || answer.Failure is not null)
            {
                decisionLimit.Unused();
                break;
            }

            decisionLimit.Made(item.Id);
            if (MasterGuard.ParkReason(answer, [], Options) is not null || answer.Option is not { } option)
            {
                continue;
            }

            if (option == 1)
            {
                if (!await tasks.CloseAsync(item.Id, $"Closed by the pool master after the weekly check ({item.Group}): {answer.Reason}", ct).ConfigureAwait(false))
                {
                    continue;
                }
            }
            else
            {
                await tasks.CommentAsync(item.Id, $"Kept open by the pool master: {answer.Reason}", ct).ConfigureAwait(false);
            }

            made.Add(state.AddDecision(item.Id, DecisionKinds.WeeklyCheck, question, option == 1 ? ClosedAnswer : KeptAnswer, answer.Reason, null, clock.GetUtcNow()));
        }

        return made;
    }

    /// <summary>Undoes a decision: a closed task is reopened. A task that runs now is left alone (false).</summary>
    public static bool Undo(PoolStateStore state, Tasks.LocalTaskService? tasks, PoolDecision decision, string author, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Answer == ClosedAnswer && tasks is not null && Tasks.LocalTaskService.TryParseNumber(decision.WorkItemId, out var number))
        {
            tasks.Reopen(number, author);
        }

        return state.Revert(decision.Id, at);
    }
}
