using System.Collections.Concurrent;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;
using Autopilot.TestSupport;
using FakeLauncher = Autopilot.Cli.Tests.CommandLineLimitGateTests.FakeLauncher;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0290: in the extra test slot only a pass of the new tests on the old code counts at once.</summary>
public sealed class GateExtraSlotTests
{
    private const string Extra = "gate-basetests test slot: extra";
    private const string Normal = "gate-basetests test slot: normal";

    private sealed record Run(IReadOnlyList<BaseTestResult>? OnBase, List<string> Lines, string Log);

    private static ProcessResult Ended(int exitCode, string output, bool timedOut = false) =>
        new(exitCode, output, string.Empty, output, timedOut, TimeSpan.Zero);

    private static void WriteFailedTrx(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "result.trx"), """
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
              <ResultSummary><Counters total="1" failed="1" notExecuted="0" /></ResultSummary>
              <Results><UnitTestResult testName="Demo.Tests.Feature0Tests.Works" outcome="Failed" /></Results>
            </TestRun>
            """);
    }

    private static ProcessResult FailedTest(string folder)
    {
        WriteFailedTrx(folder);
        return Ended(1, "a test failed");
    }

    /// <summary>Collects the facts of a branch that adds <paramref name="classes"/> test classes.</summary>
    private static async Task<Run> CollectAsync(FakeLauncher launcher, int classes = 1, GateTestSlots? slots = null, Action<string>? onLine = null)
    {
        using var repo = await TestRepo.CreateAsync();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("tests/Demo.Tests/NewTests.cs", "namespace Demo.Tests;\n"
            + string.Concat(Enumerable.Range(0, classes).Select(i => $"public class Feature{i}Tests {{ [Fact] public void Works() {{ }} }}\n")));
        var head = (await repo.Git.CommitAllAsync(repo.Root, "add tests"))!;
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "build", Test = "dotnet test" } };
        var lines = new ConcurrentQueue<string>();
        using var scope = GateProgress.Begin(new GateProgress(line => { lines.Enqueue(line); onLine?.Invoke(line); }, _ => { }));
        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = launcher, TestSlots = slots ?? new GateTestSlots() }
            .CollectAsync("001", baseCommit, head, new Evidence("001", null, null, null), CancellationToken.None);
        return new Run(input.Tests.NewTestsOnBase, [.. lines], input.Tests.Log);
    }

    private static void AssertExtraThenNormal(Run run)
    {
        var slots = run.Lines.Where(l => l.Contains("gate-basetests test slot:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, slots.Count);
        Assert.Contains(Extra, slots[0], StringComparison.Ordinal);
        Assert.Contains(Normal, slots[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("failed test")]
    [InlineData("crash")]
    [InlineData("build error")]
    [InlineData("no result")]
    [InlineData("not started")]
    public async Task A_run_of_the_extra_slot_that_does_not_pass_is_repeated_and_only_the_repeat_counts(string how)
    {
        var folders = new List<string>();
        var launcher = new FakeLauncher
        {
            BaseRun = (number, folder) =>
            {
                folders.Add(folder);
                if (number > 1)
                {
                    return null;
                }

                return how switch
                {
                    "timeout" => Ended(1, "slow", timedOut: true),
                    "failed test" => FailedTest(folder),
                    "crash" => Ended(1, "Test host process crashed"),
                    "build error" => Ended(1, "error CS0103: not found"),
                    "no result" => Ended(0, "ran"),
                    _ => throw new IOException("the shell could not be started"),
                };
            },
        };

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
        AssertExtraThenNormal(run);
        Assert.NotEqual(folders[0], folders[1]);
        Assert.Equal(BaseTestOutcome.PassesOnBase, Assert.Single(run.OnBase!).Outcome);
    }

    [Fact]
    public async Task A_test_that_fails_again_on_the_repeat_counts_as_a_failure_on_the_old_code()
    {
        var launcher = new FakeLauncher { BaseRun = (_, folder) => FailedTest(folder) };

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
        AssertExtraThenNormal(run);
        Assert.Equal(BaseTestOutcome.FailsOnBase, Assert.Single(run.OnBase!).Outcome);
    }

    [Fact]
    public async Task The_result_files_of_the_extra_slot_never_decide_the_repeat()
    {
        // The repeat writes no result at all: the failed test of the first run must not be read for it.
        var launcher = new FakeLauncher { BaseRun = (number, folder) => number == 1 ? FailedTest(folder) : Ended(1, "crash") };

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
        Assert.Null(run.OnBase);
    }

    [Fact]
    public async Task A_command_line_the_shell_refuses_is_not_repeated()
    {
        var launcher = new FakeLauncher { BaseRun = (_, _) => Ended(1, CommandLineLimit.Refusal + Environment.NewLine) };

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 1, run.Log);
        Assert.Null(run.OnBase);
        Assert.Single(run.Lines, l => l.Contains("gate-basetests test slot:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(6, true)]
    public async Task A_run_of_at_most_5_classes_takes_the_extra_slot_and_a_larger_one_waits_for_the_normal_one(int classes, bool waits)
    {
        var slots = new GateTestSlots();
        var launcher = new FakeLauncher();
        Task<IDisposable>? held = null;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Line(string line)
        {
            // The normal slot is taken just before the run of the new tests asks for its slot.
            if (held is null && line.Contains(" gate-basetests build ended", StringComparison.Ordinal))
            {
                held = slots.AcquireAsync(1, null, CancellationToken.None);
            }
            else if (line.Contains($" gate-basetests test {GateTestSlots.WaitingText}", StringComparison.Ordinal))
            {
                waiting.TrySetResult();
            }
        }

        var collect = CollectAsync(launcher, classes, slots, Line);
        await Wait.ForAsync(Task.WhenAny(waiting.Task, collect), "the gate to wait for a slot or to end");

        Assert.Equal(waits, waiting.Task.IsCompleted);
        if (waits)
        {
            Assert.Empty(launcher.BaseTestRuns);
        }

        (await Wait.ForAsync(held!, "the slot the test holds")).Dispose();
        var run = await Wait.ForAsync(collect, "the gate to end");
        Assert.Contains(run.Lines, l => l.Contains(waits ? Normal : Extra, StringComparison.Ordinal));
        Assert.Equal(classes, run.OnBase!.Count);
    }
}
