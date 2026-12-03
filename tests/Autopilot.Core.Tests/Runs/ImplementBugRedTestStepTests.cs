using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Runs;

public sealed class ImplementBugRedTestStepTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;

    public ImplementBugRedTestStepTests() =>
        _store = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            foreach (var f in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeRunner(RedTestRunResult result) : IRedTestRunner
    {
        public string? Commit { get; private set; }

        public string? Command { get; private set; }

        public Task<RedTestRunResult> RunAsync(string commit, string testCommand, CancellationToken ct)
        {
            Commit = commit;
            Command = testCommand;
            return Task.FromResult(result);
        }
    }

    private PipelineRun ImplementingRun()
    {
        var run = _store.Create("472", T0);
        _store.Transition(run.Id, RunState.Qualifying, T0.AddMinutes(1));
        _store.Transition(run.Id, RunState.Qualified, T0.AddMinutes(2));
        return _store.Transition(run.Id, RunState.Implementing, T0.AddMinutes(3), "branch: autopilot/472");
    }

    [Fact]
    public async Task Test_that_builds_and_fails_on_the_target_passes_and_its_output_is_saved()
    {
        var run = ImplementingRun();
        var fake = new FakeRunner(new RedTestRunResult(true, false, "Failed Foo.Bar\nExpected 1 but got 2"));
        var step = new ImplementBugRedTestStep(fake, _store);

        var result = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);

        Assert.True(result.Passed);
        Assert.Equal(BugRedTestOutcome.FailsOnTarget, result.Outcome);
        Assert.Equal("abc123", fake.Commit);
        Assert.Equal("dotnet test", fake.Command);
        Assert.Equal("Failed Foo.Bar\nExpected 1 but got 2", new ImplementBugRedTestStep(fake, _store).SavedOutput(run.Id));
        Assert.Equal(RunState.Implementing, _store.Get(run.Id)!.State);
    }

    [Fact]
    public async Task Test_that_passes_on_the_target_is_rejected_and_its_output_is_kept()
    {
        var run = ImplementingRun();
        var step = new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, true, "Passed: 1")), _store);

        var result = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Equal(BugRedTestOutcome.PassesOnTarget, result.Outcome);
        Assert.Equal("Passed: 1", step.SavedOutput(run.Id));
    }

    [Fact]
    public async Task Test_that_does_not_build_on_the_target_does_not_pass()
    {
        var run = ImplementingRun();
        var step = new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(false, false, "error CS0117: no Fix")), _store);

        var result = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Equal(BugRedTestOutcome.DoesNotBuild, result.Outcome);
        Assert.Equal("error CS0117: no Fix", step.SavedOutput(run.Id));
    }

    [Fact]
    public async Task Test_that_does_not_build_moves_the_run_to_needs_human_with_a_question_naming_the_entry_point()
    {
        var run = ImplementingRun();
        var output = "Foo.cs(9,20): error CS1061: 'OrderService' does not contain a definition for 'FixTotal' and no accessible extension method";
        var step = new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(false, false, output)), _store);

        var result = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);

        Assert.Equal(RunState.NeedsHuman, result.MovedTo);
        Assert.Contains("OrderService.FixTotal", result.Question);
        var stored = _store.Get(run.Id)!;
        Assert.Equal(RunState.NeedsHuman, stored.State);
        Assert.Equal(NextStep.WaitForPerson, RunStateMachine.NextStepFor(stored.State));
        Assert.Contains(_store.Events(run.Id), e => e.ToState == RunState.NeedsHuman && e.Note!.Contains("OrderService.FixTotal"));
        Assert.Equal(output, step.SavedOutput(run.Id));
    }

    [Fact]
    public async Task Failing_test_and_passing_test_do_not_move_the_run()
    {
        var run = ImplementingRun();
        var failing = await new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, false, "x")), _store)
            .RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);
        var passing = await new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, true, "x")), _store)
            .RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(5), CancellationToken.None);

        Assert.Null(failing.MovedTo);
        Assert.Null(passing.MovedTo);
        Assert.Equal(RunState.Implementing, _store.Get(run.Id)!.State);
    }

    [Theory]
    [InlineData("error CS0103: The name 'Fix' does not exist in the current context", "Fix")]
    [InlineData("error CS0246: The type or namespace name 'Fixer' could not be found", "Fixer")]
    [InlineData("error CS0117: something else", null)]
    public void Missing_entry_point_is_read_from_the_compiler_output(string output, string? expected) =>
        Assert.Equal(expected, ImplementBugRedTestStep.MissingEntryPoint(output));

    [Fact]
    public void Question_without_a_named_entry_point_still_says_what_is_wrong() =>
        Assert.Contains("an entry point that the target commit does not have", ImplementBugRedTestStep.Question("error CS0117: x"));

    [Fact]
    public void Nothing_is_saved_before_the_step_ran()
    {
        var run = ImplementingRun();
        Assert.Null(new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, false, "")), _store).SavedOutput(run.Id));
    }

    [Fact]
    public async Task First_failed_reproduction_allows_a_retry()
    {
        var run = ImplementingRun();
        var fake = new FakeRunner(new RedTestRunResult(true, true, "Passed: 1"));
        var step = new ImplementBugRedTestStep(fake, _store);

        var first = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);

        Assert.Equal(BugRedTestOutcome.PassesOnTarget, first.Outcome);
        Assert.Null(first.MovedTo);
        Assert.Equal(RunState.Implementing, _store.Get(run.Id)!.State);
        Assert.Equal(1, step.Attempts(run.Id));
    }

    [Fact]
    public async Task Second_failed_reproduction_blocks_the_run_with_a_could_not_reproduce_note()
    {
        var run = ImplementingRun();
        var step = new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, true, "Passed: 1")), _store);
        await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);

        var second = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(5), CancellationToken.None);

        Assert.Equal(BugRedTestOutcome.Blocked, second.Outcome);
        Assert.False(second.Passed);
        Assert.Equal(RunState.Failed, _store.Get(run.Id)!.State);
        Assert.Equal(NextStep.None, RunStateMachine.NextStepFor(RunState.Failed));
        Assert.Contains(_store.Events(run.Id), e => e.ToState == RunState.Failed && e.Note!.Contains("could not reproduce"));
        Assert.Equal(2, step.Attempts(run.Id));
    }

    [Fact]
    public async Task Rerun_after_the_block_starts_no_third_attempt()
    {
        var run = ImplementingRun();
        var fake = new CountingRunner();
        var step = new ImplementBugRedTestStep(fake, _store);
        await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4), CancellationToken.None);
        await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(5), CancellationToken.None);

        var third = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(6), CancellationToken.None);

        Assert.Equal(BugRedTestOutcome.Blocked, third.Outcome);
        Assert.Equal(2, fake.Calls);
        Assert.Equal(2, step.Attempts(run.Id));
    }

    [Fact]
    public async Task Attempt_that_fails_on_the_target_is_not_a_failed_reproduction()
    {
        var run = ImplementingRun();
        var step = new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, false, "Failed")), _store);
        for (var i = 0; i < 3; i++)
        {
            var r = await step.RunAsync(run.Id, "abc123", "dotnet test", T0.AddMinutes(4 + i), CancellationToken.None);
            Assert.True(r.Passed);
        }

        Assert.Equal(RunState.Implementing, _store.Get(run.Id)!.State);
    }

    private sealed class CountingRunner : IRedTestRunner
    {
        public int Calls { get; private set; }

        public Task<RedTestRunResult> RunAsync(string commit, string testCommand, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new RedTestRunResult(true, true, "Passed"));
        }
    }

    [Fact]
    public async Task Step_needs_an_implementing_run()
    {
        var run = _store.Create("472", T0);
        var step = new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, false, "x")), _store);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => step.RunAsync(run.Id, "abc123", "dotnet test", T0, CancellationToken.None));
    }
}
