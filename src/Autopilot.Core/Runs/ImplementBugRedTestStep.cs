namespace Autopilot.Core.Runs;

/// <summary>What running the test command on the target commit gave.</summary>
public sealed record RedTestRunResult(bool Built, bool Passed, string Output);

/// <summary>Builds and runs a test command on one commit. The real one checks the commit out; tests use a fake.</summary>
public interface IRedTestRunner
{
    Task<RedTestRunResult> RunAsync(string commit, string testCommand, CancellationToken ct);
}

/// <summary>How the red test behaved on the target commit.</summary>
public enum BugRedTestOutcome
{
    /// <summary>The test builds on the target commit and fails there: the bug is shown.</summary>
    FailsOnTarget,

    /// <summary>The test passes on the target commit, so it does not show the bug. Rejected.</summary>
    PassesOnTarget,

    /// <summary>The test does not build on the target commit.</summary>
    DoesNotBuild,
}

public sealed record BugRedTestResult(BugRedTestOutcome Outcome, string Output)
{
    /// <summary>The step passes only when the test builds on the target commit and fails there.</summary>
    public bool Passed => Outcome == BugRedTestOutcome.FailsOnTarget;
}

/// <summary>
/// Implement step Red test for a bug (task 472, slice 1). Runs the given test command on the target commit
/// (the commit the work branch was cut from), keeps the output in the run's event log and passes only when the
/// test builds there and fails. The run must be Implementing; the step does not move it.
/// </summary>
public sealed class ImplementBugRedTestStep(IRedTestRunner runner, PipelineRunStore store)
{
    private const string Prefix = "red-test output: ";

    public async Task<BugRedTestResult> RunAsync(string runId, string targetCommit, string testCommand, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetCommit);
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        if (run.State != RunState.Implementing)
        {
            throw new InvalidOperationException($"Run {runId} is {run.State}; the red test runs while it is Implementing.");
        }

        var result = await runner.RunAsync(targetCommit, testCommand, ct).ConfigureAwait(false);
        var outcome = !result.Built ? BugRedTestOutcome.DoesNotBuild
            : result.Passed ? BugRedTestOutcome.PassesOnTarget
            : BugRedTestOutcome.FailsOnTarget;
        var output = result.Output ?? string.Empty;
        store.Annotate(runId, at, Prefix + outcome + "\n" + output);
        return new BugRedTestResult(outcome, output);
    }

    /// <summary>The output saved by the last red-test run of this run, or null when none was saved.</summary>
    public string? SavedOutput(string runId)
    {
        var note = store.Events(runId)
            .LastOrDefault(e => e.Note is not null && e.Note.StartsWith(Prefix, StringComparison.Ordinal))?.Note;
        if (note is null)
        {
            return null;
        }

        var newline = note.IndexOf('\n');
        return newline < 0 ? string.Empty : note[(newline + 1)..];
    }
}
