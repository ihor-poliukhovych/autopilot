using System.Collections.Concurrent;
using System.Xml.Linq;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;
using Autopilot.TestSupport;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0346: a base run that failed because of the computer is repeated, never cached, never compared with and proves nothing.</summary>
public sealed class EnvironmentFailureTests
{
    private const string InotifyText = "The configured user limit (128) on the number of inotify instances has been reached, or the per-process limit on the number of open file descriptors has been reached.";
    private const string Inotify = "System.IO.IOException : " + InotifyText;
    private const string OpenFiles = "System.IO.IOException : Too many open files : '/etc/hosts'";
    private const string Assertion = "Assert.Equal() Failure: Values differ\nExpected: 1\nActual:   2";
    private const string CrashLine = "The active test run was aborted. Reason: Test host process crashed : Process terminated.";

    /// <summary>The result of one test command: the failed tests with their messages, next to one test that passes.</summary>
    private sealed record Answer(params (string Test, string Message)[] Failed)
    {
        public bool Crashed { get; init; }

        public bool NoReport { get; init; }

        public bool TimedOut { get; init; }

        public string? Output { get; init; }
    }

    private static readonly Answer Good = new();

    /// <summary>Answers each test command by its step: head, base, base-filtered (only the failing tests), rerun or new (the new tests on the base).</summary>
    private sealed class Machine(Func<string, int, Answer> answer) : IProcessLauncher
    {
        private readonly ConcurrentDictionary<string, int> _runs = new();

        public Func<Task>? BeforeBase { get; init; }

        public Func<string, string?>? FailsBuild { get; init; }

        public int Runs(string step) => _runs.GetValueOrDefault(step);

        public async Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
        {
            var command = launch.CommandLine;
            if (!command.StartsWith("dotnet test", StringComparison.Ordinal))
            {
                return FailsBuild?.Invoke(launch.WorkingDirectory) is { } error ? Ended(1, error) : Ended(0, "built");
            }

            var folder = CommandLineLimitGateTests.FakeLauncher.ResultsFolder(command);
            var step = folder.Contains("-retry", StringComparison.Ordinal) ? "rerun"
                : folder.Contains("gate-basetests-trx", StringComparison.Ordinal) ? "new"
                : folder.Contains("gate-head-trx", StringComparison.Ordinal) ? "head"
                : command.Contains("FullyQualifiedName~", StringComparison.Ordinal) ? "base-filtered" : "base";
            var result = answer(step, _runs.AddOrUpdate(step, 1, (_, n) => n + 1));
            if (step == "base" && BeforeBase is not null)
            {
                await BeforeBase();
            }

            if (!result.NoReport)
            {
                Write(folder, result);
            }

            return Ended(result.Failed.Length > 0 || result.Crashed || result.NoReport ? 1 : 0, result.Output ?? (result.Crashed ? CrashLine : "ran")) with { TimedOut = result.TimedOut };
        }

        private static void Write(string folder, Answer answer)
        {
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            Directory.CreateDirectory(folder);
            new XElement(ns + "TestRun",
                new XElement(ns + "ResultSummary",
                    new XElement(ns + "Counters", new XAttribute("total", answer.Failed.Length + 1), new XAttribute("failed", answer.Failed.Length), new XAttribute("notExecuted", 0)),
                    answer.Crashed ? new XElement(ns + "RunInfos", new XElement(ns + "RunInfo", new XAttribute("outcome", "Error"), new XElement(ns + "Text", CrashLine))) : null),
                new XElement(ns + "Results",
                    new XElement(ns + "UnitTestResult", new XAttribute("testName", "Demo.Tests.Old.Works"), new XAttribute("outcome", "Passed")),
                    answer.Failed.Select(t => new XElement(ns + "UnitTestResult", new XAttribute("testName", t.Test), new XAttribute("outcome", "Failed"),
                        new XElement(ns + "Output", new XElement(ns + "ErrorInfo", new XElement(ns + "Message", t.Message)))))))
                .Save(Path.Combine(folder, "result.trx"));
        }

        private static ProcessResult Ended(int exitCode, string output) => new(exitCode, output, string.Empty, output, false, TimeSpan.Zero);
    }

    private sealed class Change(TestRepo repo, string baseCommit, string head) : IDisposable
    {
        public TestRepo Repo => repo;

        public string BaseCommit => baseCommit;

        public TempFolder Cache { get; } = new();

        public ConcurrentQueue<string> Lines { get; } = new();

        public AutopilotConfig Config { get; init; } = new() { Commands = new CommandsConfig { Build = "build", Test = "dotnet test" } };

        public string[] CacheFiles => Directory.GetFiles(Cache.Path, "*.json");

        public async Task<(GateInput Input, GateDecision Decision)> JudgeAsync(Machine machine, string task = "001", Action<string>? onLine = null)
        {
            using var scope = GateProgress.Begin(new GateProgress(line => { Lines.Enqueue(line); onLine?.Invoke(line); }, _ => { }));
            var input = await new GateFactsCollector(repo.Git, Config, repo.WorktreeRoot) { Launcher = machine, BaseCacheFolder = Cache.Path, TestSlots = new GateTestSlots() }
                .CollectAsync(task, baseCommit, head, new Evidence(task, null, null, null), CancellationToken.None);
            return (input, MergeGate.Evaluate(input, Config));
        }

        public void Dispose()
        {
            Cache.Dispose();
            repo.Dispose();
        }
    }

    private static async Task<Change> ChangeAsync(params string[] newClasses)
    {
        var repo = await TestRepo.CreateAsync();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Code.cs", "class Code { }\n");
        foreach (var name in newClasses)
        {
            repo.Write($"tests/Demo.Tests/{name}.cs", $"namespace Demo.Tests; public class {name} {{ [Fact] public void Works() {{ }} }}\n");
        }

        return new Change(repo, baseCommit, (await repo.Git.CommitAllAsync(repo.Root, "change"))!);
    }

    private static Answer Failure(string kind) => kind switch
    {
        "inotify" => new Answer(("Demo.Tests.Site.Opens", Inotify), ("Demo.Tests.Real.Works", Assertion)),
        "open files" => new Answer(("Demo.Tests.Site.Opens", OpenFiles)),
        "crash" => new Answer { Crashed = true },
        _ => new Answer { NoReport = true, Output = CrashLine },
    };

    [Theory]
    [InlineData("inotify", "the inotify limit of the computer was reached")]
    [InlineData("open files", "the limit of open files was reached")]
    [InlineData("crash", "the test host crashed")]
    [InlineData("crash without a report", "the test host crashed")]
    public async Task A_base_that_fails_twice_from_the_environment_stops_the_gate_as_an_infrastructure_failure_and_is_not_cached(string kind, string cause)
    {
        using var change = await ChangeAsync();
        var machine = new Machine((step, _) => step is "base" or "rerun" ? Failure(kind) : Good);

        var stop = await Assert.ThrowsAsync<GateTimedOutException>(() => change.JudgeAsync(machine));

        Assert.Equal(2, machine.Runs("base"));
        Assert.Contains(cause, stop.Message, StringComparison.Ordinal);
        Assert.Contains($"infrastructure failure: {cause}", stop.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("the base is red", stop.Log, StringComparison.Ordinal);
        // The pool keeps the task in the queue and uses no retry, as for a timeout (ADR 0034).
        var failure = Autopilot.Core.Pool.AgentFailure.Describe(stop.Message);
        Assert.True(failure.Environment);
        Assert.Equal($"The gate's base run failed twice because of the computer, not because of the code: {cause}.", failure.Reason);
        Assert.Empty(change.CacheFiles);
        Assert.Empty(Directory.GetDirectories(change.Repo.WorktreeRoot));
    }

    [Fact]
    public async Task The_repeat_of_a_base_run_counts_when_it_has_no_failure_of_the_environment()
    {
        using var change = await ChangeAsync();
        var machine = new Machine((step, n) => step == "base" && n == 1 ? Failure("inotify")
            : step is "base" or "rerun" ? new Answer(("Demo.Tests.Real.Works", Assertion)) : Good);

        var (input, _) = await change.JudgeAsync(machine);

        Assert.Equal(2, machine.Runs("base"));
        Assert.Equal(["Demo.Tests.Real.Works"], input.Tests.BaseRed!.Names);
        Assert.Equal(2, change.CacheFiles.Length);
        Assert.Contains(change.Lines, l => l.Contains("gate-base infrastructure failure: the inotify limit of the computer was reached", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(786)]
    public async Task Ordinary_failures_are_cached_and_compared_however_many_they_are(int count)
    {
        using var change = await ChangeAsync();
        var red = new Answer([.. Enumerable.Range(0, count).Select(i => ($"Demo.Tests.Real.Case{i}", i % 2 == 0 ? Assertion : "System.NullReferenceException : Object reference not set to an instance of an object."))]);
        var machine = new Machine((step, _) => step is "base" or "rerun" ? red : Good);

        var (input, _) = await change.JudgeAsync(machine);
        var (again, _) = await change.JudgeAsync(machine);

        Assert.Equal(1, machine.Runs("base"));
        Assert.Equal(count, input.Tests.BaseRed!.Count);
        Assert.Equal(count, again.Tests.BaseRed!.Count);
        Assert.Contains("reused the cached result", again.Tests.Log, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_older_cached_result_is_used_only_when_its_tests_passed(bool passed)
    {
        using var change = await ChangeAsync();
        await change.JudgeAsync(new Machine((step, _) => step is "base" or "rerun" && !passed ? new Answer(("Demo.Tests.Site.Opens", Assertion)) : Good));
        // What an older version wrote for a base that failed on the inotify limit: the same entry, which does not say why it failed.
        foreach (var file in change.CacheFiles)
        {
            var text = File.ReadAllText(file);
            Assert.Contains("\"version\": 4", text, StringComparison.Ordinal);
            File.WriteAllText(file, text.Replace("\"version\": 4", "\"version\": 3", StringComparison.Ordinal));
        }

        var machine = new Machine((_, _) => Good);
        var (input, _) = await change.JudgeAsync(machine);

        Assert.Equal(passed ? 0 : 1, machine.Runs("base"));
        Assert.Null(input.Tests.BaseRed);
        Assert.Equal(!passed, input.Tests.Log.Contains("does not say whether the environment caused them", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_branch_result_with_failures_of_the_environment_is_not_kept_as_the_base_of_the_next_task_and_is_still_rejected()
    {
        using var change = await ChangeAsync();
        var machine = new Machine((step, _) => step is "head" or "rerun" ? Failure("inotify") : Good);

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.Contains("branch result not cached: infrastructure failure", input.Tests.Log, StringComparison.Ordinal);
        Assert.Empty(change.CacheFiles);
        Assert.Contains(decision.Findings, f => f.RuleId == "tests.pass");
    }

    [Fact]
    public async Task A_test_the_branch_broke_is_not_excused_when_it_fails_on_the_base_only_from_the_environment()
    {
        using var change = await ChangeAsync();
        var broken = new Answer(("Demo.Tests.Broken.Works", Assertion), ("Demo.Tests.Other.Works", Assertion));
        var machine = new Machine((step, _) => step is "head" or "rerun" ? broken
            : step == "base-filtered" ? new Answer(("Demo.Tests.Broken.Works", Inotify)) : Good);

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.Equal(1, machine.Runs("base-filtered"));
        Assert.Equal(1, machine.Runs("base"));
        Assert.Empty(input.Tests.FailedTestsBefore!);
        Assert.Contains("Demo.Tests.Broken.Works", Assert.Single(decision.Findings, f => f.RuleId == "tests.pass").Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_words_of_a_crash_in_the_output_of_a_run_of_only_the_failing_tests_do_not_stop_the_gate()
    {
        using var change = await ChangeAsync();
        var broken = new Answer(("Demo.Tests.Broken.Works", Assertion), ("Demo.Tests.Old2.Works", Assertion));
        var machine = new Machine((step, _) => step is "head" or "rerun" ? broken
            : step == "base-filtered" ? new Answer(("Demo.Tests.Old2.Works", Assertion)) { Output = "first\n" + CrashLine } : Good);

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.Equal(1, machine.Runs("base-filtered"));
        Assert.Equal(0, machine.Runs("base"));
        Assert.Equal(["Demo.Tests.Old2.Works"], input.Tests.FailedTestsBefore);
        Assert.Contains("Demo.Tests.Broken.Works", Assert.Single(decision.Findings, f => f.RuleId == "tests.pass").Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("inotify")]
    [InlineData("crash without a report")]
    public async Task A_gate_that_waited_for_the_same_base_stops_too_and_does_not_run_it_again(string kind)
    {
        using var change = await ChangeAsync();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Line(string line)
        {
            if (line.Contains("waiting for another task's build and test of the same base", StringComparison.Ordinal))
            {
                waiting.TrySetResult();
            }
        }

        var machine = new Machine((step, _) => step is "base" or "rerun" ? Failure(kind) : Good) { BeforeBase = () => Wait.ForAsync(waiting.Task, "the other gate to wait") };
        var gates = new[] { "001", "002" }.Select(id => Assert.ThrowsAsync<GateTimedOutException>(() => change.JudgeAsync(machine, id, Line))).ToList();
        await Task.WhenAll(gates);

        Assert.Equal(2, machine.Runs("base"));
    }

    [Fact]
    public async Task The_configured_run_after_a_project_only_run_that_failed_from_the_environment_is_the_one_repeat()
    {
        using var repo = await TestRepo.CreateAsync(GateFactsCollectorTests.TwoProjectFiles());
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("src/Lib/a.cs", "class A { int x; }\n");
        var head = (await repo.Git.CommitAllAsync(repo.Root, "change lib"))!;
        using var change = new Change(repo, baseCommit, head)
        {
            Config = new AutopilotConfig
            {
                Gate = new GateConfig { Scope = "affected", BaseBuildsOnlyTestProjects = true },
                Commands = new CommandsConfig { Build = "dotnet build \"Autopilot.slnx\"", Test = "dotnet test \"Autopilot.slnx\"" },
            },
        };
        var machine = new Machine((step, _) => step is "base" or "rerun" ? Failure("inotify") : Good);

        var stop = await Assert.ThrowsAsync<GateTimedOutException>(() => change.JudgeAsync(machine));

        Assert.Contains("the run that built only the test projects was not wholly good", stop.Log, StringComparison.Ordinal);
        Assert.Equal(2, machine.Runs("base"));
    }

    private static Answer NewTests(params (string Class, string Message)[] failed) => new([.. failed.Select(f => ($"Demo.Tests.{f.Class}.Works", f.Message))]);

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task A_new_test_that_fails_on_the_base_only_from_the_environment_does_not_prove_the_fix(int classes)
    {
        // One class takes the extra slot, six take the normal queue. Both are repeated once, and the last result is looked at too.
        var names = Enumerable.Range(0, classes).Select(i => $"Fix{i}Tests").ToArray();
        using var change = await ChangeAsync(names);
        var machine = new Machine((step, _) => step == "new" ? NewTests([.. names.Select(n => (n, Inotify))]) : Good);

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.Equal(2, machine.Runs("new"));
        Assert.All(input.Tests.NewTestsOnBase!, r => Assert.Equal(BaseTestOutcome.EnvironmentOnBase, r.Outcome));
        Assert.Equal(MergeGate.TestsNotRunRule, AutoMergeRules.PersonHold(decision)?.RuleId);
        var report = GateReport.Create(input, decision, change.Config).FactsTable();
        Assert.Contains("not proved (failed on base only because of the computer)", report, StringComparison.Ordinal);
        Assert.DoesNotContain("proves the fix", report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task A_new_test_that_fails_on_an_assertion_in_the_repeat_proves_the_fix(int classes)
    {
        var names = Enumerable.Range(0, classes).Select(i => $"Fix{i}Tests").ToArray();
        using var change = await ChangeAsync(names);
        var machine = new Machine((step, n) => step == "new" ? NewTests([.. names.Select(c => (c, n == 1 ? Inotify : Assertion))]) : Good);

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.All(input.Tests.NewTestsOnBase!, r => Assert.Equal(BaseTestOutcome.FailsOnBase, r.Outcome));
        Assert.Null(AutoMergeRules.PersonHold(decision));
    }

    [Theory]
    [InlineData(1, "timeout")]
    [InlineData(6, "timeout")]
    [InlineData(1, "no report")]
    [InlineData(6, "no report")]
    [InlineData(1, "not started")]
    [InlineData(6, "not started")]
    public async Task A_new_test_that_failed_from_the_environment_holds_the_change_when_the_repeat_gives_no_usable_result(int classes, string repeat)
    {
        var names = Enumerable.Range(0, classes).Select(i => $"Fix{i}Tests").ToArray();
        using var change = await ChangeAsync(names);
        var machine = new Machine((step, n) => step != "new" ? Good
            : n == 1 ? NewTests([.. names.Select(c => (c, Inotify))])
            : repeat == "timeout" ? new Answer { TimedOut = true }
            : repeat == "no report" ? new Answer { NoReport = true, Output = "stopped" }
            : throw new IOException("the shell could not be started"));

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.Equal(2, machine.Runs("new"));
        Assert.Equal(classes, input.Tests.NewTestsOnBase?.Count);
        Assert.All(input.Tests.NewTestsOnBase!, r => Assert.Equal(BaseTestOutcome.EnvironmentOnBase, r.Outcome));
        Assert.Equal(MergeGate.TestsNotRunRule, AutoMergeRules.PersonHold(decision)?.RuleId);
    }

    [Fact]
    public async Task Each_class_has_its_own_verdict_and_another_failure_of_the_class_proves_the_fix()
    {
        using var change = await ChangeAsync("FixTests", "SiteTests");
        var machine = new Machine((step, _) => step == "new"
            ? new Answer(("Demo.Tests.FixTests.Works", Assertion), ("Demo.Tests.FixTests.Opens", Inotify), ("Demo.Tests.SiteTests.Works", Inotify)) : Good);

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.Equal([("FixTests", BaseTestOutcome.FailsOnBase), ("SiteTests", BaseTestOutcome.EnvironmentOnBase)], input.Tests.NewTestsOnBase!.Select(r => (r.ClassName, r.Outcome)));
        Assert.Null(AutoMergeRules.PersonHold(decision));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_test_host_that_crashes_on_the_base_does_not_prove_the_fix_but_an_assertion_before_the_crash_does(bool assertion)
    {
        using var change = await ChangeAsync("FixTests");
        var machine = new Machine((step, _) => step == "new" ? (assertion ? NewTests(("FixTests", Assertion)) : new Answer()) with { Crashed = true } : Good);

        var (input, decision) = await change.JudgeAsync(machine);

        Assert.Equal(assertion ? BaseTestOutcome.FailsOnBase : BaseTestOutcome.EnvironmentOnBase, Assert.Single(input.Tests.NewTestsOnBase!).Outcome);
        Assert.Equal(assertion ? null : MergeGate.TestsNotRunRule, AutoMergeRules.PersonHold(decision)?.RuleId);
    }

    [Theory]
    [InlineData("error MSB4018: The task failed unexpectedly.\nSystem.IO.IOException: Too many open files : '/repo/obj/a.cache'", BaseTestOutcome.EnvironmentOnBase)]
    [InlineData("Fix.cs(1,1): error CS0103: no such name\nSystem.IO.IOException: Too many open files : '/repo/obj/a.cache'", BaseTestOutcome.DoesNotBuildOnBase)]
    public async Task A_build_that_fails_on_the_base_only_from_the_environment_does_not_prove_the_fix(string output, BaseTestOutcome expected)
    {
        using var change = await ChangeAsync("FixTests");
        // The good result of the base is cached by the first gate, so only the build for the new tests fails in the second.
        await change.JudgeAsync(new Machine((_, _) => Good));
        var machine = new Machine((_, _) => Good) { FailsBuild = folder => folder.Contains("@gate-basetests-", StringComparison.Ordinal) ? output : null };

        var (input, _) = await change.JudgeAsync(machine);

        Assert.Equal(expected, Assert.Single(input.Tests.NewTestsOnBase!).Outcome);
    }

    [Theory]
    [InlineData(Inotify, "a test failed because of the environment (the inotify limit of the computer was reached): System.IO.IOException : The configured user limit (128)")]
    [InlineData("System.TimeoutException : slow\nsecond line", "a test did not fail on a known assertion: System.TimeoutException : slow")]
    public async Task The_progress_says_which_rule_refused_a_run_and_the_first_line_of_its_message(string message, string expected)
    {
        using var change = await ChangeAsync("FixTests");

        await change.JudgeAsync(new Machine((step, _) => step == "new" ? NewTests(("FixTests", message)) : Good));

        var line = Assert.Single(change.Lines, l => l.Contains("gate-basetests refused the run in the extra test slot: ", StringComparison.Ordinal));
        Assert.Contains(expected, line, StringComparison.Ordinal);
        Assert.DoesNotContain("second line", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Inotify, BaseRunProof.InotifyCause)]
    [InlineData("Class fixture type 'Site' threw in its constructor\n---- " + Inotify, BaseRunProof.InotifyCause)]
    [InlineData("Class fixture type 'Site' threw in its constructor\r\n---- " + Inotify, BaseRunProof.InotifyCause)]
    [InlineData("System.AggregateException : One or more errors occurred. (" + InotifyText + ")\n---- " + Inotify, BaseRunProof.InotifyCause)]
    [InlineData("OneTimeSetUp: System.Exception : start\n  ----> " + Inotify, BaseRunProof.InotifyCause)]
    [InlineData("Test method Demo.Site.Opens threw exception: \nSystem.IO.IOException: " + InotifyText, BaseRunProof.InotifyCause)]
    [InlineData("Initialization method Demo.Site.Start threw exception. System.IO.IOException: " + InotifyText, BaseRunProof.InotifyCause)]
    [InlineData(OpenFiles, BaseRunProof.OpenFilesCause)]
    [InlineData("System.Net.Sockets.SocketException : Too many open files in system", BaseRunProof.OpenFilesCause)]
    [InlineData("System.Net.Sockets.SocketException (24): Too many open files", BaseRunProof.OpenFilesCause)]
    [InlineData("System.ComponentModel.Win32Exception : An error occurred trying to start process 'git' with working directory '/r'. Too many open files", BaseRunProof.OpenFilesCause)]
    [InlineData("System.IO.IOException : The file exists.", null)]
    [InlineData("System.InvalidOperationException : Too many open files", null)]
    [InlineData("Assert.Equal() Failure: Strings differ\nExpected: \"System.IO.IOException : Too many open files\"\nActual:   \"ok\"", null)]
    [InlineData("Assert.Contains() Failure: Sub-string not found\nString:    \"" + Inotify + "\"", null)]
    [InlineData(CrashLine, null)]
    [InlineData("System.TimeoutException : The operation has timed out.", null)]
    [InlineData("", null)]
    public void Only_the_named_exceptions_of_the_runtime_are_the_environment(string message, string? cause) =>
        Assert.Equal(cause, BaseRunProof.EnvironmentCause(message));

    [Fact]
    public async Task The_words_of_a_crash_inside_a_test_message_or_the_output_are_not_a_crash()
    {
        using var change = await ChangeAsync();
        var red = new Answer(("Demo.Tests.Real.Works", "first\n" + CrashLine)) { Output = "first\n" + CrashLine };
        var machine = new Machine((step, _) => step is "base" or "rerun" ? red : Good);

        var (input, _) = await change.JudgeAsync(machine);

        Assert.Equal(1, machine.Runs("base"));
        Assert.Equal(1, input.Tests.BaseRed!.Count);
    }
}
