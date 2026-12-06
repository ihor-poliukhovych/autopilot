using System.Text;

namespace Autopilot.Core.Runs;

/// <summary>Whether a post-deploy check step may be run on production.</summary>
public enum ProdSafety
{
    /// <summary>No mark given. A step like this is rejected.</summary>
    Unmarked,
    SafeOnProd,
    NotSafeOnProd,
}

/// <summary>One step of the post-deploy check.</summary>
public sealed record PostDeployCheckStep(string Text, ProdSafety Safety);

/// <summary>What the step made of a non-unit reproduction.</summary>
public sealed record NonUnitReproductionResult(bool Accepted, IReadOnlyList<string> Errors, string? PullRequestSection)
{
    public static NonUnitReproductionResult Rejected(params string[] errors) => new(false, errors, null);
}

/// <summary>
/// Implement step for a bug that no unit test can show (task 472, slice 3). The bug was reproduced in the dev
/// environment; the step keeps that evidence in the run's records and builds the "Post-deploy check" section of the
/// pull request text, where every step says whether it is safe on prod. A step with no mark rejects the whole input.
/// </summary>
public sealed class NonUnitReproduction(PipelineRunStore store)
{
    private const string EvidencePrefix = "reproduction evidence: ";

    public NonUnitReproductionResult Record(
        string runId, string evidence, IReadOnlyList<PostDeployCheckStep> checks, DateTimeOffset at)
    {
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        if (run.State != RunState.Implementing)
        {
            throw new InvalidOperationException($"Run {runId} is {run.State}; the reproduction is recorded while it is Implementing.");
        }

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(evidence))
        {
            errors.Add("The reproduction evidence is empty.");
        }

        if (checks.Count == 0)
        {
            errors.Add("The post-deploy check has no steps.");
        }

        for (var i = 0; i < checks.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(checks[i].Text))
            {
                errors.Add($"Check step {i + 1} has no text.");
            }

            if (checks[i].Safety == ProdSafety.Unmarked)
            {
                errors.Add($"Check step {i + 1} is not marked 'safe on prod' or 'not safe on prod'.");
            }
        }

        if (errors.Count > 0)
        {
            return NonUnitReproductionResult.Rejected([.. errors]);
        }

        store.Annotate(runId, at, EvidencePrefix + evidence);
        return new NonUnitReproductionResult(true, [], RenderSection(checks));
    }

    /// <summary>The "Post-deploy check" section for the pull request text.</summary>
    public static string RenderSection(IReadOnlyList<PostDeployCheckStep> checks)
    {
        var text = new StringBuilder("## Post-deploy check\n\n");
        text.Append("A unit test cannot show this bug. After the deploy, run these steps in order:\n\n");
        for (var i = 0; i < checks.Count; i++)
        {
            var mark = checks[i].Safety == ProdSafety.SafeOnProd ? "safe on prod" : "not safe on prod";
            text.Append(i + 1).Append(". ").Append(checks[i].Text.Trim()).Append(" (").Append(mark).Append(")\n");
        }

        return text.ToString();
    }

    /// <summary>The evidence saved by the last record of this run, or null when none was saved.</summary>
    public string? SavedEvidence(string runId) =>
        store.Events(runId)
            .LastOrDefault(e => e.Note is not null && e.Note.StartsWith(EvidencePrefix, StringComparison.Ordinal))
            ?.Note?[EvidencePrefix.Length..];
}
