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
    public void Nothing_is_saved_before_the_step_ran()
    {
        var run = ImplementingRun();
        Assert.Null(new ImplementBugRedTestStep(new FakeRunner(new RedTestRunResult(true, false, "")), _store).SavedOutput(run.Id));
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
