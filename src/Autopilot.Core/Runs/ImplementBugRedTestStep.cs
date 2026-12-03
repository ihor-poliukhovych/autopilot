using System.Text.RegularExpressions;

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

    /// <summary>Two attempts did not show the bug: the run is blocked and no further attempt starts.</summary>
    Blocked,
}

public sealed record BugRedTestResult(BugRedTestOutcome Outcome, string Output, string? Question = null, RunState? MovedTo = null)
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
    private const string QuestionPrefix = "red-test question: ";

    public async Task<BugRedTestResult> RunAsync(string runId, string targetCommit, string testCommand, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetCommit);
        ArgumentException.ThrowIfNullOrWhiteSpace(testCommand);
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        if (run.State == RunState.Failed && IsBlocked(runId))
        {
            // Already blocked: a rerun of the step starts no further attempt.
            return new BugRedTestResult(BugRedTestOutcome.Blocked, SavedOutput(runId) ?? string.Empty, MovedTo: run.State);
        }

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
        if (outcome != BugRedTestOutcome.FailsOnTarget && Attempts(runId, failedOnly: true) >= MaxAttempts)
        {
            var blocked = store.Transition(runId, RunState.Failed, at, BlockedNote);
            return new BugRedTestResult(BugRedTestOutcome.Blocked, output, MovedTo: blocked.State);
        }

        if (outcome != BugRedTestOutcome.DoesNotBuild)
        {
            return new BugRedTestResult(outcome, output);
        }

        // The test calls something the target commit does not have. No pull request: a person decides.
        var question = Question(output);
        var moved = store.Transition(runId, RunState.NeedsHuman, at, QuestionPrefix + question);
        return new BugRedTestResult(outcome, output, question, moved.State);
    }

    /// <summary>How many reproduction attempts a run gets before it is blocked.</summary>
    public const int MaxAttempts = 2;

    /// <summary>The note on the move that blocks a run.</summary>
    public const string BlockedNote = "could not reproduce: the failing test did not show the bug in two attempts";

    /// <summary>Counts the attempts in the run's event log; with <paramref name="failedOnly"/> only those that did not fail on the target.</summary>
    public int Attempts(string runId, bool failedOnly = false) =>
        store.Events(runId).Count(e => e.Note is not null && e.Note.StartsWith(Prefix, StringComparison.Ordinal)
            && (!failedOnly || !e.Note.StartsWith(Prefix + BugRedTestOutcome.FailsOnTarget, StringComparison.Ordinal)));

    private bool IsBlocked(string runId) =>
        store.Events(runId).Any(e => e.ToState == RunState.Failed && e.Note == BlockedNote);

    /// <summary>The question for a test that does not build: it names the entry point the test needs and the target does not have.</summary>
    public static string Question(string buildOutput)
    {
        var entry = MissingEntryPoint(buildOutput);
        var named = entry is null ? "an entry point that the target commit does not have" : $"'{entry}'";
        return $"The failing test does not build on the target commit: it calls {named}, which does not exist there. "
            + "A bug test must use an entry point that already exists, not one the fix adds. "
            + "Which existing entry point should the test use, or may the test be changed to reach the bug another way?";
    }

    /// <summary>The first member or name the compiler reports as missing, or null when the output names none.</summary>
    public static string? MissingEntryPoint(string buildOutput)
    {
        var member = MissingMember.Match(buildOutput);
        if (member.Success)
        {
            return member.Groups["type"].Value + "." + member.Groups["name"].Value;
        }

        var name = MissingName.Match(buildOutput);
        return name.Success ? name.Groups["name"].Value : null;
    }

    private static readonly Regex MissingMember = new(
        @"'(?<type>[^']+)' does not contain a definition for '(?<name>[^']+)'", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex MissingName = new(
        @"The name '(?<name>[^']+)' does not exist|type or namespace name '(?<name>[^']+)' could not be found", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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
