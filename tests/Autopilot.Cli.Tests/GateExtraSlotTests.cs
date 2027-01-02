using System.Collections.Concurrent;
using System.Xml.Linq;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;
using Autopilot.TestSupport;
using FakeLauncher = Autopilot.Cli.Tests.CommandLineLimitGateTests.FakeLauncher;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0290: in the extra test slot a run of the new tests on the old code counts at once only when it proves something about the code.</summary>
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

    private static void WriteTrx(string folder, string file, params (int Class, string? Message)[] tests)
    {
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var failed = tests.Count(t => t.Message is not null);
        Directory.CreateDirectory(folder);
        new XElement(ns + "TestRun",
            new XElement(ns + "ResultSummary",
                new XElement(ns + "Counters", new XAttribute("total", tests.Length), new XAttribute("failed", failed), new XAttribute("notExecuted", 0))),
            new XElement(ns + "Results", tests.Select(t => new XElement(ns + "UnitTestResult",
                new XAttribute("testName", $"Demo.Tests.Feature{t.Class}Tests.Works"),
                new XAttribute("outcome", t.Message is null ? "Passed" : "Failed"),
                t.Message is null ? null : new XElement(ns + "Output", new XElement(ns + "ErrorInfo", new XElement(ns + "Message", t.Message)))))))
            .Save(Path.Combine(folder, file));
    }

    /// <summary>A launcher whose first filtered base run fails with these messages, one test of its own class for each; later runs pass.</summary>
    private static FakeLauncher FailsFirstWith(string output, params string[] messages) => new()
    {
        BaseRun = (number, folder) =>
        {
            if (number > 1)
            {
                return null;
            }

            WriteTrx(folder, "result.trx", [.. messages.Select((m, i) => (i, (string?)m))]);
            return Ended(1, output);
        },
    };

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
    [InlineData("MSB error")]
    [InlineData("error CS in a message")]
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
                    "MSB error" => Ended(1, "C:\\x.targets(5,5): error MSB3027: Could not copy the file. [C:\\x.csproj]"),
                    "error CS in a message" => Ended(1, "  Expected the output to hold error CS0103"),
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
    [InlineData("Assert.Equal() Failure: Values differ\nExpected: 1\nActual:   2")]
    [InlineData("Assert.True() Failure\nExpected: True\nActual:   False")]
    [InlineData("Assert.Throws() Failure: No exception was thrown\nExpected: typeof(System.InvalidOperationException)")]
    [InlineData("  Expected: 2\n  But was:  1")]
    [InlineData("  Assert.That(actual, Is.EqualTo(2))\n  Expected: 2\n  But was:  1")]
    [InlineData("Assert.AreEqual failed. Expected:<1>. Actual:<2>. ")]
    [InlineData("Assert.IsTrue failed. the list was empty")]
    [InlineData("CollectionAssert.AreEqual failed. ")]
    public async Task An_assertion_failure_counts_at_once_and_does_not_wait_for_the_normal_slot(string message)
    {
        var slots = new GateTestSlots();
        var launcher = FailsFirstWith("a test failed", message);
        Task<IDisposable>? held = null;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Line(string line)
        {
            if (held is null && line.Contains(" gate-basetests build ended", StringComparison.Ordinal))
            {
                held = slots.AcquireAsync(1, null, CancellationToken.None);
            }
            else if (line.Contains($" gate-basetests test {GateTestSlots.WaitingText}", StringComparison.Ordinal))
            {
                waiting.TrySetResult();
            }
        }

        var collect = CollectAsync(launcher, 1, slots, Line);
        await Wait.ForAsync(Task.WhenAny(waiting.Task, collect), "the gate to wait for a slot or to end");

        Assert.False(waiting.Task.IsCompleted, "the gate waited for the normal slot");
        var run = await Wait.ForAsync(collect, "the gate to end");
        (await Wait.ForAsync(held!, "the slot the test holds")).Dispose();
        Assert.True(launcher.BaseTestRuns.Count == 1, run.Log);
        Assert.Equal(BaseTestOutcome.FailsOnBase, Assert.Single(run.OnBase!).Outcome);
    }

    [Theory]
    [InlineData("System.TimeoutException : The operation has timed out.")]
    [InlineData("System.Threading.Tasks.TaskCanceledException : A task was canceled.")]
    [InlineData("System.NullReferenceException : Object reference not set to an instance of an object.", 3)]
    [InlineData("gave up waiting for the server")]
    [InlineData("")]
    [InlineData("Assert.All() Failure: 1 out of 1 items in the collection did not pass.", 3)]
    [InlineData("Assert.Collection() Failure: Item comparison failure", 3)]
    [InlineData("Assert.Throws() Failure: Exception type was not an exact match", 3)]
    [InlineData("  Expected: No Exception to be thrown\n  But was:  <System.TimeoutException: slow>")]
    [InlineData("  Expected: <System.ArgumentException>\n  But was:  <System.TimeoutException: slow>")]
    [InlineData("  Assert.That(caughtException, expression)\n  Expected: <System.ArgumentException>", 3)]
    [InlineData("Assert.ThrowsException failed. Expected exception type:<System.ArgumentException>. Actual exception type:<System.TimeoutException>.")]
    [InlineData("Assert.Null() Failure: Value is not null\nExpected: null\nActual:   System.TimeoutException: slow\n   at Xunit.Record.ExceptionAsync(Func`1 testCode)")]
    [InlineData("Assert.IsType() Failure: Value is not the exact type\nExpected: typeof(System.InvalidOperationException)\nActual:   typeof(System.TimeoutException)")]
    [InlineData("Assert.Multiple() Failure: Multiple failures were encountered\n---- System.TimeoutException : a\n---- System.TimeoutException : b")]
    [InlineData("Assert.Equal() Failure: Exception thrown during comparison\nExpected: 1\nActual:   2\n---- System.TimeoutException : slow")]
    [InlineData("Assert.Empty() Failure: Collection was not empty\nCollection: [System.TimeoutException: slow]")]
    [InlineData("  Expected: null\n  But was:  <System.TimeoutException: slow>")]
    [InlineData("Assert.AreEqual failed. Expected:<(null)>. Actual:<System.TimeoutException: slow>. ")]
    [InlineData("Assert.IsInstanceOfType failed. Expected type:<System.String>. Actual type:<System.TimeoutException>.")]
    [InlineData("Assert.IsNull failed. ", 3)]
    [InlineData("Expected: the server answers", 3)]
    public async Task A_failure_that_is_not_known_as_an_assertion_is_repeated_and_the_pass_of_the_repeat_counts(string message, int runs = 2)
    {
        var launcher = FailsFirstWith("a test failed", message);

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == runs, run.Log);
        AssertExtraThenNormal(run);
        Assert.Equal(BaseTestOutcome.PassesOnBase, Assert.Single(run.OnBase!).Outcome);
    }

    [Fact]
    public async Task An_exception_named_far_down_a_long_message_is_seen()
    {
        var message = "Assert.Equal() Failure: Values differ\nExpected: " + new string('x', 4000) + "\nActual:   System.TimeoutException: slow";
        var launcher = FailsFirstWith("a test failed", message);

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
    }

    [Fact]
    public async Task A_message_above_the_length_cap_is_not_judged_and_is_repeated()
    {
        var message = "Assert.Equal() Failure: Values differ\n"
            + string.Concat(Enumerable.Repeat("Actual: 1 ", (Autopilot.Core.Facts.BaseRunProof.MaxMessageLength / 10) + 1000));
        var launcher = FailsFirstWith("a test failed", message);

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
    }

    [Fact]
    public async Task One_assertion_failure_together_with_one_timeout_is_repeated()
    {
        var launcher = FailsFirstWith("two tests failed", "Assert.Equal() Failure: Values differ", "System.TimeoutException : slow");

        var run = await CollectAsync(launcher, 2);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
        Assert.All(run.OnBase!, r => Assert.Equal(BaseTestOutcome.PassesOnBase, r.Outcome));
    }

    [Fact]
    public async Task A_timeout_of_a_test_that_failed_on_an_assertion_in_another_result_file_is_seen()
    {
        var launcher = new FakeLauncher
        {
            BaseRun = (number, folder) =>
            {
                if (number > 1)
                {
                    return null;
                }

                WriteTrx(folder, "a.trx", (0, "Assert.Equal() Failure: Values differ"));
                WriteTrx(folder, "b.trx", (0, "System.TimeoutException : slow"));
                return Ended(1, "a test failed");
            },
        };

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
    }

    [Theory]
    [InlineData("Test host process crashed")]
    [InlineData("The active test run was aborted. Reason: unknown")]
    [InlineData("/x.targets(5,5): error MSB3027: Could not copy the file. [/x.csproj]")]
    public async Task An_assertion_failure_beside_a_sign_of_a_broken_run_is_repeated(string output)
    {
        var launcher = FailsFirstWith(output, "Assert.Equal() Failure: Values differ");

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
    }

    [Theory]
    [InlineData("/w/tests/NewTests.cs(3,5): error CS0103: The name 'Missing' does not exist in the current context [/w/tests/Demo.csproj]")]
    [InlineData("CSC : error CS5001: Program does not contain a static 'Main' method [/w/tests/Demo.csproj]")]
    public async Task A_compile_error_counts_at_once(string output)
    {
        var launcher = new FakeLauncher { BaseRun = (_, _) => Ended(1, output) };

        var run = await CollectAsync(launcher);

        // As in the normal queue: the test command left no result, so the run was not possible.
        Assert.True(launcher.BaseTestRuns.Count == 1, run.Log);
        Assert.Null(run.OnBase);
    }

    [Theory]
    [InlineData("CSC : error CS2012: Cannot open '/w/obj/Demo.dll' for writing [/w/tests/Demo.csproj]")]
    [InlineData("CSC : error CS0006: Metadata file '/w/bin/Lib.dll' could not be found [/w/tests/Demo.csproj]")]
    [InlineData("/x.targets(5,5): error NETSDK1004: Assets file not found. [/x.csproj]")]
    [InlineData("/x.csproj : error NU1301: Unable to load the service index [/x.csproj]")]
    [InlineData("CSC : error CS0009: Metadata file '/w/bin/Lib.dll' could not be opened [/w/tests/Demo.csproj]")]
    [InlineData("CSC : error CS1504: Source file '/w/tests/NewTests.cs' could not be opened [/w/tests/Demo.csproj]")]
    public async Task A_build_error_that_a_busy_computer_can_cause_is_repeated(string output)
    {
        var launcher = new FakeLauncher { BaseRun = (number, _) => number == 1 ? Ended(1, output) : null };

        var run = await CollectAsync(launcher);

        Assert.True(launcher.BaseTestRuns.Count == 2, run.Log);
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
