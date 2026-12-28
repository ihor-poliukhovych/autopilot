using System.Collections.Concurrent;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.TestSupport;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0262: every place of the real <see cref="GateFactsCollector"/> that runs tests takes a test slot first.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class GateTestSlotWiringTests
{
    private const string NewTestFile = "tests/Demo.Tests/NewFeatureTests.cs";

    [Fact]
    public async Task The_full_head_test_step_waits_for_a_slot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        await AssertWaitsAsync("gate-head", "gate-head", new GateConfig());
    }

    [Fact]
    public async Task The_always_run_tests_wait_for_a_slot_and_keep_it_for_the_full_test_step()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        var gate = new GateConfig { AlwaysRunTests = [new AlwaysRunTest { Project = "tests/Demo.Tests/Demo.Tests.csproj" }] };
        var (lines, next) = await AssertWaitsAsync("gate-head", "gate-head always-run", gate, queueNext: true);

        // The gate asked for no second slot, so the one that asked while the always-run tests ran got it only after the full step.
        Assert.Equal(1, lines.Count(l => l.Contains("gate-head", StringComparison.Ordinal) && l.Contains(GateTestSlots.WaitingText, StringComparison.Ordinal)));
        var at = await Wait.ForAsync(next!, "the slot after the gate's head run");
        Assert.Contains(lines.Take(at), l => l.Contains("gate-head test ended", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_filtered_base_run_waits_for_a_slot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        using var logs = new TempFolder();
        // It fails a run whose result names a failed test; the last line lets every other run end with 0.
        var fake = GateFactsCollectorTests.LoggingDotnet(Path.Combine(logs.Path, "calls.log")) + "exit /b 0\n";

        var (lines, _) = await AssertWaitsAsync("gate-base", "gate-base", new GateConfig(), headTrx: FailedTrx("Demo.Broken"), fakeScript: fake);

        // The wait was that of the filtered run, not of a full base run that another place would have covered.
        Assert.Single(lines, l => l.Contains("gate-base test started", StringComparison.Ordinal) && l.Contains("--filter", StringComparison.Ordinal));
        Assert.Single(lines, l => l.Contains("gate-base test started", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_run_of_the_new_tests_on_the_base_waits_for_a_slot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet is a cmd script.
        }

        // One class is a small run (ADR 0290): it waits for the extra slot, not the normal one.
        await AssertWaitsAsync("gate-basetests", "gate-basetests", new GateConfig(), newTestFile: true, holdExtra: true);
    }

    [Fact]
    public async Task The_collector_of_a_registered_project_uses_the_slots_of_its_workspace_folder()
    {
        using var temp = new TempFolder();
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.txt"] = "a" });
        var workspace = new Autopilot.Core.Workspace.Workspace(temp.Combine("workspace"));

        var facts = ProjectServices.CreateFacts(repo.Git, new AutopilotConfig(), repo.WorktreeRoot, repo.Root, temp.Combine("data"), workspace);

        Assert.Equal(Path.Combine(workspace.Root, GateTestSlots.FolderName), facts.TestSlots.Folder);
    }

    private static string FailedTrx(string name) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun id="1" name="run" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <TestDefinitions>
            <UnitTest name="{name}" id="1"><TestMethod className="Demo" name="Broken" /></UnitTest>
          </TestDefinitions>
          <Results><UnitTestResult testId="1" testName="{name}" outcome="Failed" /></Results>
          <ResultSummary outcome="Failed">
            <Counters total="1" executed="1" passed="0" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
          </ResultSummary>
        </TestRun>
        """;

    /// <summary>
    /// Runs a real gate and takes the only slot as soon as the build of <paramref name="buildLabel"/> ended, so the tests that
    /// follow it must wait: the gate writes the wait and starts no test command until the slot is released.
    /// </summary>
    private static async Task<(List<string> Lines, Task<int>? Next)> AssertWaitsAsync(
        string buildLabel, string waitLabel, GateConfig gate, bool queueNext = false, string? headTrx = null, bool newTestFile = false, string? fakeScript = null, bool holdExtra = false)
    {
        using var fake = new GateFactsCollectorTests.FakeDotnetOnPath(fakeScript);
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["result.trx"] = GateFactsCollectorTests.Trx(1, 0),
            ["tests/Demo.Tests/Demo.Tests.csproj"] = "<Project />",
        });
        var baseCommit = await repo.Git.GetCommitAsync("main");
        var worktree = Path.Combine(repo.WorktreeRoot, "001");
        await repo.Git.AddWorktreeAsync(worktree, "autopilot/001", "main");
        File.WriteAllText(Path.Combine(worktree, "result.trx"), headTrx ?? GateFactsCollectorTests.Trx(2, 0));
        if (newTestFile)
        {
            File.WriteAllText(Path.Combine(worktree, NewTestFile), "namespace Demo.Tests; public class NewFeatureTests { [Fact] public void Works() { } }\n");
        }

        var head = await repo.Git.CommitAllAsync(worktree, "change");
        await repo.Git.RemoveWorktreeAsync(worktree);

        var slots = new GateTestSlots();
        var lines = new ConcurrentQueue<string>();
        Task<IDisposable>? held = null;
        Task<int>? next = null;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Line(string line)
        {
            lines.Enqueue(line);
            if (held is null && line.Contains($" {buildLabel} build ended", StringComparison.Ordinal))
            {
                held = (holdExtra ? slots.Extra : slots).AcquireAsync(1, null, CancellationToken.None);
            }
            else if (line.Contains($" {waitLabel} test {GateTestSlots.WaitingText}", StringComparison.Ordinal))
            {
                waiting.TrySetResult();
            }
            else if (queueNext && next is null && line.Contains($" {waitLabel} test started", StringComparison.Ordinal))
            {
                next = QueueAsync();
            }
        }

        async Task<int> QueueAsync()
        {
            using var slot = await slots.AcquireAsync(1, null, CancellationToken.None);
            return lines.Count;
        }

        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "echo built", Test = "dotnet test" }, Gate = gate };
        using var scope = GateProgress.Begin(new GateProgress(Line, _ => { }));
        var run = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { TestSlots = slots }
            .CollectAsync("001", baseCommit, head!, new Evidence("001", null, null, null), CancellationToken.None);

        await Wait.ForAsync(Task.WhenAny(waiting.Task, run), "the gate to wait for a slot or to end");
        Assert.True(waiting.Task.IsCompleted, $"The gate ran without waiting for a slot:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}");
        Assert.DoesNotContain(lines, l => l.Contains($" {waitLabel} test started", StringComparison.Ordinal));

        (await Wait.ForAsync(held!, "the slot the test holds")).Dispose();
        await Wait.ForAsync(run, "the gate to end");
        return ([.. lines], next);
    }
}
