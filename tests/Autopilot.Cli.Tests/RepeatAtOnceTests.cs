using System.Collections.Concurrent;
using System.Xml.Linq;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0347: a run in the extra test slot that proves nothing is repeated there at once, and counts when both runs failed in the same way.</summary>
public sealed class RepeatAtOnceTests
{
    private const string Node = "node:assert:126\n  throw new AssertionError(obj);\nAssertionError [ERR_ASSERTION]: the panel is not shown\n    at Object.<anonymous> (/w/tests/panel.test.mjs:12:8)";
    private const string Inotify = "System.IO.IOException : The configured user limit (128) on the number of inotify instances has been reached, or the per-process limit on the number of open file descriptors has been reached.";
    private const string Accepted = "gate-basetests accepted the repeat in the extra test slot: ";
    private const string NotAccepted = "gate-basetests did not accept the repeat in the extra test slot: ";
    private const string NotRepeated = "gate-basetests does not repeat the run at once: ";

    /// <summary>What one run of the new tests does: the failed tests of class FixTests by method and message, and how the command ends.</summary>
    private sealed record Answer(params (string Method, string? Message)[] Failed)
    {
        public string Output { get; init; } = "ran";

        public bool TimedOut { get; init; }

        public bool NoReport { get; init; }

        public int? ExitCode { get; init; }

        public bool AnotherTest { get; init; }

        public TimeSpan Takes { get; init; }

        /// <summary>Failed tests that the report counts and does not name.</summary>
        public int Unnamed { get; init; }
    }

    private static readonly Answer Pass = new();

    private static Answer Fails(string? message, string method = "Works") => new((method, message));

    /// <summary>Answers the runs of the new tests on the base in order; every other command succeeds.</summary>
    private sealed class Machine(FakeTimeProvider clock, Answer[] answers) : IProcessLauncher
    {
        public List<TimeSpan> Limits { get; } = [];

        public Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
        {
            var command = launch.CommandLine;
            var folder = command.StartsWith("dotnet test", StringComparison.Ordinal) ? CommandLineLimitGateTests.FakeLauncher.ResultsFolder(command) : null;
            var answer = Pass;
            if (folder?.Contains("gate-basetests-trx", StringComparison.Ordinal) == true)
            {
                answer = answers[Limits.Count];
                Limits.Add(launch.Timeout!.Value);
                clock.Advance(answer.Takes);
            }

            if (folder is not null && !answer.NoReport)
            {
                Write(folder, answer);
            }

            return Task.FromResult(new ProcessResult(answer.ExitCode ?? (answer.Failed.Length > 0 || answer.NoReport ? 1 : 0), answer.Output, string.Empty, answer.Output, answer.TimedOut, answer.Takes));
        }

        private static void Write(string folder, Answer answer)
        {
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            XElement Result(string method, string outcome, string? message) => new(ns + "UnitTestResult",
                new XAttribute("testName", $"Demo.Tests.FixTests.{method}"), new XAttribute("outcome", outcome),
                message is null ? null : new XElement(ns + "Output", new XElement(ns + "ErrorInfo", new XElement(ns + "Message", message))));
            List<XElement> results = [Result("Old", "Passed", null), .. answer.Failed.Select(f => Result(f.Method, "Failed", f.Message))];
            if (answer.AnotherTest)
            {
                results.Add(Result("Another", "Passed", null));
            }

            Directory.CreateDirectory(folder);
            new XElement(ns + "TestRun",
                new XElement(ns + "ResultSummary", new XElement(ns + "Counters", new XAttribute("total", results.Count + answer.Unnamed), new XAttribute("failed", answer.Failed.Length + answer.Unnamed), new XAttribute("notExecuted", 0))),
                new XElement(ns + "Results", results)).Save(Path.Combine(folder, "result.trx"));
        }
    }

    private sealed record Run(BaseTestOutcome? Outcome, int Runs, List<TimeSpan> Limits, List<string> Lines, string Log)
    {
        /// <summary>The test slots the new tests took, in order.</summary>
        public string Slots => string.Join(", ", Lines.Where(l => l.Contains("gate-basetests test slot: ", StringComparison.Ordinal)).Select(l => l.Split("test slot: ")[1].Split(',')[0]));

        public string Said(string start) => Assert.Single(Lines, l => l.Contains(start, StringComparison.Ordinal)).Split(start)[1];
    }

    private static Task<Run> RunAsync(params Answer[] answers) => RunClassesAsync(["FixTests"], answers);

    private static async Task<Run> RunClassesAsync(string[] classes, params Answer[] answers)
    {
        using var repo = await TestRepo.CreateAsync();
        var baseCommit = await repo.Git.GetCommitAsync("main");
        repo.Write("tests/Demo.Tests/FixTests.cs", "namespace Demo.Tests;\n" + string.Concat(classes.Select(c => $"public class {c} {{ [Fact] public void Works() {{ }} }}\n")));
        var head = (await repo.Git.CommitAllAsync(repo.Root, "add a test"))!;
        var clock = new FakeTimeProvider();
        var machine = new Machine(clock, answers);
        var config = new AutopilotConfig { Commands = new CommandsConfig { Build = "build", Test = "dotnet test" } };
        var lines = new ConcurrentQueue<string>();
        using var scope = GateProgress.Begin(new GateProgress(lines.Enqueue, _ => { }));
        var input = await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = machine, TestSlots = new GateTestSlots(), Clock = clock }
            .CollectAsync("001", baseCommit, head, new Evidence("001", null, null, null), CancellationToken.None);
        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
        return new Run(input.Tests.NewTestsOnBase?[0].Outcome, machine.Limits.Count, machine.Limits, [.. lines], input.Tests.Log);
    }

    [Theory]
    [InlineData(Node)]
    [InlineData("Assert.All() Failure: 1 out of 2 items in the collection did not pass.\n[1]: Item: 2\n     Error: Assert.Equal() Failure: Values differ")]
    [InlineData("System.NullReferenceException : Object reference not set to an instance of an object.")]
    public async Task The_same_failure_twice_counts_without_the_normal_queue(string message)
    {
        var run = await RunAsync(Fails(message), Fails(message));

        Assert.Equal(2, run.Runs);
        Assert.Equal("extra", run.Slots);
        Assert.Equal(BaseTestOutcome.FailsOnBase, run.Outcome);
        Assert.Contains(run.Lines, l => l.EndsWith("gate-basetests repeats the run at once in the extra test slot", StringComparison.Ordinal));
        Assert.Equal("the same tests failed in the same way", run.Said(Accepted));
        Assert.DoesNotContain(run.Lines, l => l.Contains("repeated in the normal queue", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_repeat_that_passes_after_a_run_that_failed_goes_to_the_normal_queue_and_only_that_run_counts()
    {
        var run = await RunAsync(Fails(Node), Pass, Fails(Node));

        Assert.Equal(3, run.Runs);
        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal("it passes and the first run failed", run.Said(NotAccepted));
        Assert.Equal(BaseTestOutcome.FailsOnBase, run.Outcome);
    }

    [Fact]
    public async Task A_first_run_that_passes_counts_at_once()
    {
        var run = await RunAsync(Pass);

        Assert.Equal(1, run.Runs);
        Assert.Equal("extra", run.Slots);
        Assert.Equal(BaseTestOutcome.PassesOnBase, run.Outcome);
    }

    [Theory]
    [InlineData("another message", "Demo.Tests.FixTests.Works failed with another message")]
    [InlineData("another test", "not the same tests ran and failed")]
    [InlineData("one more failed test", "not the same tests ran and failed")]
    [InlineData("one more test that passes", "not the same tests ran and failed")]
    [InlineData("timeout", "the run timed out")]
    [InlineData("crash", "the test run crashed or was aborted: The active test run was aborted. Reason: Test host process crashed")]
    [InlineData("environment", "it failed because of the environment: the inotify limit of the computer was reached")]
    [InlineData("no report", "it left no result file")]
    [InlineData("pass without a report", "it left no result file")]
    public async Task A_repeat_that_is_not_the_same_failure_goes_to_the_normal_queue_and_only_that_run_counts(string repeat, string why)
    {
        var second = repeat switch
        {
            "another message" => Fails(Node.Replace("not shown", "not closed", StringComparison.Ordinal)),
            "another test" => Fails(Node, "Opens"),
            "one more failed test" => new Answer(("Works", Node), ("Opens", Node)),
            "one more test that passes" => Fails(Node) with { AnotherTest = true },
            "timeout" => Fails(Node) with { TimedOut = true },
            "crash" => Fails(Node) with { Output = "The active test run was aborted. Reason: Test host process crashed" },
            "environment" => Fails(Inotify),
            "no report" => new Answer { NoReport = true },
            _ => new Answer { NoReport = true, ExitCode = 0 },
        };

        var run = await RunAsync(Fails(Node), second, Pass);

        Assert.True(run.Runs == 3, run.Log);
        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal(why, run.Said(NotAccepted));
        Assert.Equal(BaseTestOutcome.PassesOnBase, run.Outcome);
    }

    [Theory]
    [InlineData("timeout", "the run timed out")]
    [InlineData("crash", "the test run crashed or was aborted: Test host process crashed")]
    [InlineData("build tools", "an error of the build tools or of a file they could not use: /x.targets(5,5): error MSB3027: Could not copy the file.")]
    [InlineData("environment", "it failed because of the environment: the inotify limit of the computer was reached")]
    [InlineData("no report", "it left no result file")]
    [InlineData("no failed test", "the command failed without a failed test")]
    [InlineData("unnamed test", "a result file counts a failed test that it does not name")]
    [InlineData("no message", "Demo.Tests.FixTests.Works failed without a message")]
    [InlineData("long message", "Demo.Tests.FixTests.Works failed with a message that is too long to compare")]
    [InlineData("TimeoutException", "Demo.Tests.FixTests.Works failed on a timeout or a cancelled task")]
    [InlineData("cancelled task", "Demo.Tests.FixTests.Works failed on a timeout or a cancelled task")]
    [InlineData("Node timeout", "Demo.Tests.FixTests.Works failed on a timeout or a cancelled task")]
    public async Task A_run_that_can_never_be_accepted_goes_to_the_normal_queue_at_once(string first, string why)
    {
        var answer = first switch
        {
            "timeout" => Fails(Node) with { TimedOut = true },
            "crash" => Fails(Node) with { Output = "Test host process crashed" },
            "build tools" => Fails(Node) with { Output = "/x.targets(5,5): error MSB3027: Could not copy the file." },
            "environment" => Fails(Inotify),
            "no report" => new Answer { NoReport = true },
            "no failed test" => new Answer { ExitCode = 1 },
            "unnamed test" => Fails(Node) with { Unnamed = 1 },
            "no message" => Fails(null),
            "long message" => Fails(new string('x', BaseRunProof.MaxMessageLength + 1)),
            "TimeoutException" => Fails("System.TimeoutException : slow"),
            "cancelled task" => Fails("System.Threading.Tasks.TaskCanceledException : A task was canceled."),
            _ => Fails("Error: test timed out after 5000ms"),
        };

        // The same failure a second time would be accepted if the run were repeated at once.
        var run = await RunAsync(answer, Fails("System.InvalidOperationException : the run in the normal queue"));

        Assert.True(run.Runs == 2, run.Log);
        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal(why, run.Said(NotRepeated));
        Assert.Equal(BaseTestOutcome.FailsOnBase, run.Outcome);
    }

    [Theory]
    [InlineData("Gave up waiting for: the other gate to wait.")]
    [InlineData("gave up after 3 tries")]
    [InlineData("still waiting for the page")]
    [InlineData("The Node script did not finish in 30 s.")]
    [InlineData("the panel did not appear within 5 s")]
    [InlineData("the server didn't answer after 200 ms")]
    [InlineData("the page was not ready within 00:00:05")]
    [InlineData("the operation was canceled")]
    [InlineData("The run was cancelled by its token")]
    public Task A_wait_that_gave_up_goes_to_the_normal_queue_at_once(string message) => NeverAcceptedAsync(message, "Demo.Tests.FixTests.Works failed on a timeout or a cancelled task");

    [Theory]
    [InlineData("Error: EMFILE: too many files, watch '/w/src'")]
    [InlineData("Error: ENFILE: file table overflow, open '/w/a.js'")]
    [InlineData("Error: ENOSPC: cannot write, write")]
    [InlineData("Error: spawn ENOMEM")]
    [InlineData("Error: Too many open files")]
    [InlineData("Error: System limit for number of file watchers reached")]
    [InlineData("No space left on device")]
    [InlineData("fork: Cannot allocate memory")]
    [InlineData("the number of inotify instances")]
    [InlineData("node exited with code 137")]
    [InlineData("the process ended, exit code: 143")]
    public Task A_sign_that_the_computer_was_short_of_something_goes_to_the_normal_queue_at_once(string message) =>
        NeverAcceptedAsync(message, "Demo.Tests.FixTests.Works failed with a sign that the computer was short of something or stopped a program");

    [Theory]
    [InlineData(137)]
    [InlineData(143)]
    public async Task A_command_that_was_killed_goes_to_the_normal_queue_at_once(int exitCode)
    {
        var run = await RunAsync(Fails(Node) with { ExitCode = exitCode }, Fails(Node));

        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal($"the command was stopped from outside (exit code {exitCode})", run.Said(NotRepeated));
    }

    private static async Task NeverAcceptedAsync(string message, string why)
    {
        var run = await RunAsync(Fails(message), Fails(message));

        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal(why, run.Said(NotRepeated));
    }

    [Theory]
    [InlineData("it took less than 00:00:02, but found 00:00:05.12", "it took less than 00:00:02, but found 00:00:07.90")]
    [InlineData("the answer was slow (5012 ms)", "the answer was slow (7441 ms)")]
    public async Task Two_measured_times_are_a_difference(string first, string second)
    {
        var run = await RunAsync(Fails(first), Fails(second), Pass);

        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal("Demo.Tests.FixTests.Works failed with another message", run.Said(NotAccepted));
    }

    [Fact]
    public async Task A_command_that_has_no_time_left_in_the_extra_slot_is_not_started()
    {
        // Two class names that are too long for one filter, so each run has two commands.
        string[] classes = [new string('A', 4000), new string('B', 4000)];
        var run = await RunClassesAsync(classes, Fails(Node) with { Takes = TimeSpan.FromMinutes(30) }, Pass, Pass);

        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal("the run timed out", run.Said(NotRepeated));
        Assert.Equal([TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)], run.Limits);
    }

    [Fact]
    public async Task The_result_of_the_normal_queue_is_still_checked_for_the_environment()
    {
        var run = await RunAsync(Fails(Node), Fails(Node + " again"), Fails(Inotify));

        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal(BaseTestOutcome.EnvironmentOnBase, run.Outcome);
    }

    [Fact]
    public async Task A_failure_from_the_environment_in_the_repeat_at_once_still_holds_the_change_when_the_normal_queue_gives_no_result()
    {
        var run = await RunAsync(Fails(Node), Fails(Inotify), new Answer { TimedOut = true });

        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal(BaseTestOutcome.EnvironmentOnBase, run.Outcome);
    }

    [Fact]
    public async Task Both_runs_in_the_extra_slot_share_one_time_limit_and_the_normal_queue_has_its_own()
    {
        var run = await RunAsync(Fails(Node) with { Takes = TimeSpan.FromMinutes(10) }, Fails(Node + " again"), Pass);

        Assert.Equal([TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(30)], run.Limits);
    }

    [Fact]
    public async Task A_run_that_took_more_than_half_of_the_time_limit_is_not_repeated_at_once()
    {
        var run = await RunAsync(Fails(Node) with { Takes = TimeSpan.FromMinutes(16) }, Fails(Node));

        Assert.Equal("extra, normal", run.Slots);
        Assert.Equal("a second run does not fit in the time limit of the extra test slot", run.Said(NotRepeated));
    }

    private const string First = "/w/@gate-basetests-trx-1a2b3c4d-001";

    [Theory]
    [InlineData("started 2027-01-02T10:00:01.123Z", "started 2027-01-02T10:00:09.456Z")]
    [InlineData("[10:00:01.12] not found", "[10:00:04.99] not found")]
    [InlineData("✖ opens the panel (12.5 ms)", "✖ opens the panel (48 ms)")]
    [InlineData("duration_ms 12.3", "duration_ms: 12.3", false)]
    [InlineData("duration_ms 12.3", "duration_ms 99.1")]
    [InlineData("no file /tmp/app-x1/data.json", "no file /tmp/app-y2/data.json")]
    [InlineData("at file:///tmp/app-x1/page.mjs:563:18", "at file:///tmp/app-y2/page.mjs:563:18")]
    [InlineData("at file:///tmp/app-x1/page.mjs:563:18", "at file:///tmp/app-y2/page.mjs:564:18", false)]
    [InlineData("no file /w/tmp/x1/a.js", "no file /w/tmp/y2/a.js", false)]
    [InlineData("no file C:\\Users\\Jo Do\\AppData\\Local\\Temp\\x1\\data.json", "no file C:\\Users\\Jo Do\\AppData\\Local\\Temp\\y2\\data.json")]
    [InlineData("connect ECONNREFUSED 127.0.0.1:41234", "connect ECONNREFUSED 127.0.0.1:51234")]
    [InlineData("http://localhost:41234/x gave 404", "http://localhost:51234/x gave 404")]
    [InlineData("(node:1234) Warning: no", "(node:98765) Warning: no")]
    [InlineData("id 6f9619ff-8b86-d011-b42d-00c04fc964ff", "id 7a9619ff-8b86-d011-b42d-00c04fc964aa")]
    [InlineData("id 6f9619ff8b86d011b42d00c04fc964ff", "id 7a9619ff8b86d011b42d00c04fc964aa")]
    [InlineData("object at 0x7f3a5c001230", "object at 0x7f11aa001230")]
    [InlineData(First + "/r.trx is missing", First + "-at-once/r.trx is missing")]
    [InlineData("Expected: 1\nActual: 2", "Expected: 1\nActual: 3", false)]
    [InlineData("it took 812 ms", "it took 907 ms", false)]
    [InlineData("no file /tmp/app-x1/data.json", "no file /tmp/app-x1/other.json", false)]
    [InlineData("no file /w/src/a.js", "no file /w/src/b.js", false)]
    [InlineData("http://localhost:41234/x gave 404", "http://localhost:41234/x gave 500", false)]
    [InlineData("http://site:41234/x", "http://site:51234/x", false)]
    [InlineData("commit 1a2b3c4d", "commit 9a2b3c4d", false)]
    [InlineData("error 0x80070020", "error 0x80070005", false)]
    [InlineData("object at 0x00007F3A5C001230", "object at 0x00007F11AA001230")]
    [InlineData("no file /tmp/settings.json", "no file /tmp/result.json", false)]
    [InlineData("no file C:\\Users\\Jo\\AppData\\Local\\Temp\\settings.json", "no file C:\\Users\\Jo\\AppData\\Local\\Temp\\result.json", false)]
    [InlineData("no file /tmp/tmpAbC1x9.tmp", "no file /tmp/tmpQwE2y8.tmp")]
    [InlineData("no file /tmp/app-1999504-b85dbfd8", "no file /tmp/app-2030212-b9d17972")]
    [InlineData("started at 10:00:01", "started at 10:00:04", false)]
    [InlineData("a duration_ms 12", "a duration_ms 14", false)]
    [InlineData("✖ took (5 ms) too long", "✖ took (7 ms) too long", false)]
    [InlineData("flags 0x01", "flags 0x02", false)]
    [InlineData("due 2027-01-02", "due 2027-01-03", false)]
    [InlineData("a\nb", "b\na", false)]
    [InlineData("Not found", "not found", false)]
    public void Only_what_changes_between_any_two_runs_is_taken_out_of_a_message(string first, string second, bool same = true) =>
        Assert.Equal(same, SameFailure.Comparable(first, First) == SameFailure.Comparable(second, First + "-at-once"));
}
