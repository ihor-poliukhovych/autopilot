using Autopilot.ClaudeCode.Hooks;
using Autopilot.ClaudeCode.TestSlots;
using Autopilot.Core.Facts;
using Autopilot.Core.Policy;
using Autopilot.TestSupport;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>ADR 0343: a full test run of an agent takes a test slot of the machine.</summary>
public sealed class AgentTestSlotTests : IDisposable
{
    private const string Suite = TestSlotAgent.Suite;
    private readonly string _dir = TestData.NewTempDirectory();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string SlotFolder => Path.Combine(_dir, GateTestSlots.FolderName);

    private TestSlotAgent Agent(string name) => new(_dir, name, SlotFolder);

    /// <summary>Another pool of the machine takes the one slot; it completes only when nobody holds it.</summary>
    private Task<IDisposable> OtherPool() => new GateTestSlots(SlotFolder, TimeSpan.FromMilliseconds(20)).AcquireAsync(1, null, CancellationToken.None);

    private static Task<int> Allowed(Task<int> hook) => Wait.ForAsync(hook, "the hook before the command");

    private static async Task AssertWaits(TestSlotAgent agent, Task<int> hook)
    {
        await Wait.ForAsync(Task.WhenAny(agent.Waits, hook), "the full test run to ask for a slot");
        Assert.True(agent.Waits.IsCompleted, "the full test run started while another one had the only slot");
        Assert.False(hook.IsCompleted);
    }

    [Theory]
    [InlineData("PostToolUse")]
    [InlineData("PostToolUseFailure")]
    public async Task Two_agents_of_two_pools_do_not_run_the_full_suite_at_the_same_time(string after)
    {
        await using var one = Agent("one");
        await using var two = Agent("two");
        Assert.Equal(0, await Allowed(one.BeforeAsync(Suite, "toolu_1")));

        var second = two.BeforeAsync("dotnet test", "toolu_1");
        await AssertWaits(two, second);

        Assert.Equal(0, await one.AfterAsync(Suite, "toolu_1", after));
        Assert.Equal(0, await Allowed(second));
    }

    [Fact]
    public async Task A_gate_and_an_agent_share_the_limit()
    {
        var gate = await OtherPool();
        await using var agent = Agent("one");

        var run = agent.BeforeAsync(Suite, "toolu_1");
        await AssertWaits(agent, run);

        gate.Dispose();
        Assert.Equal(0, await Allowed(run));
    }

    [Theory]
    [InlineData("dotnet test --filter FullyQualifiedName=A.B")]
    [InlineData("dotnet build")]
    public async Task A_filtered_test_run_does_not_wait_for_a_full_one(string command)
    {
        using var held = await OtherPool();
        await using var agent = Agent("one");

        Assert.Equal(0, await Allowed(agent.BeforeAsync(command, "toolu_1")));
        Assert.False(agent.Waits.IsCompleted);
    }

    [Fact]
    public async Task The_next_tool_call_frees_the_slot_when_the_hook_after_the_command_did_not_run()
    {
        await using var agent = Agent("one");
        Assert.Equal(0, await Allowed(agent.BeforeAsync(Suite, "toolu_1")));
        var other = OtherPool();
        Assert.False(other.IsCompleted);

        // A denied call shows as well that the agent goes on.
        Assert.Equal(PreToolUseHook.DenyExitCode, await agent.BeforeAsync("curl example.org", "toolu_2"));
        using var lease = await Wait.ForAsync(other, "the slot of the command that ended");
    }

    [Fact]
    public async Task An_agent_that_starts_a_second_full_run_does_not_wait_for_its_own_first_one()
    {
        await using var agent = Agent("one");
        Assert.Equal(0, await Allowed(agent.BeforeAsync(Suite, "toolu_1")));

        Assert.Equal(0, await Allowed(agent.BeforeAsync(Suite, "toolu_2")));
    }

    [Theory]
    [InlineData("dotnet test x;ls")]
    [InlineData("dotnet test App.slnx | tee out.txt")]
    public async Task A_denied_full_run_never_asks_for_a_slot(string command)
    {
        await using var agent = Agent("one");
        var policy = PolicyJson.Deserialize(File.ReadAllText(Path.Combine(agent.RunDirectory, ClaudeRunFiles.PolicyFileName)));
        Assert.True(AgentTestSlotRequest.Applies(PreToolUseHook.ParseCall(TestSlotAgent.Input("PreToolUse", command, "toolu_1").ReadToEnd()), policy));

        Assert.Equal(PreToolUseHook.DenyExitCode, await Wait.ForAsync(agent.BeforeAsync(command, "toolu_1"), "the denial"));

        Assert.False(File.Exists(Path.Combine(agent.RunDirectory, AgentTestSlotRequest.LogFileName)));
        Assert.Empty(Directory.GetFiles(AgentTestSlotFiles.FolderIn(agent.RunDirectory)));
    }

    /// <summary>A hook with a policy answer of the test, and a wait of the test before the start.</summary>
    private async Task<(int Exit, string Output)> HookAsync(
        TestSlotAgent agent, Func<PolicyDecision> decide, Func<Task> wait, TimeSpan? decisionLimit = null)
    {
        var output = new StringWriter();
        var exit = await Wait.ForAsync(
            PreToolUseHook.RunAsync(
                Path.Combine(agent.RunDirectory, ClaudeRunFiles.PolicyFileName), TestSlotAgent.Input("PreToolUse", Suite, "toolu_1"), output, new StringWriter(),
                (_, _, _) => decide(), _ => 1, beforeStart: (_, _) => wait(), decisionLimit: decisionLimit),
            "the hook");
        return (exit, output.ToString());
    }

    [Fact]
    public async Task No_answer_about_a_slot_changes_the_decision()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        var asked = 0;
        Func<Task>[] answers =
        [
            () => Task.CompletedTask,
            () => throw new InvalidOperationException("the wait failed"),
            () => Task.FromException(new IOException("the wait failed later")),
        ];

        foreach (var answer in answers)
        {
            Task Count()
            {
                asked++;
                return answer();
            }

            var denied = await HookAsync(agent, () => PolicyDecision.Deny("no"), Count);
            Assert.Equal(PreToolUseHook.DenyExitCode, denied.Exit);
            Assert.Contains("\"deny\"", denied.Output, StringComparison.Ordinal);
            Assert.Equal(0, asked);

            var allowed = await HookAsync(agent, () => PolicyDecision.Allow(), Count);
            Assert.Equal((PreToolUseHook.AllowExitCode, string.Empty), allowed);
            Assert.Equal(1, asked);
            asked = 0;
        }
    }

    [Fact]
    public async Task A_slot_that_is_already_there_does_not_allow_a_denied_call()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        Directory.CreateDirectory(AgentTestSlotFiles.FolderIn(agent.RunDirectory));
        File.WriteAllText(agent.SlotFile("toolu_1.answer"), AgentTestSlotFiles.Go);

        Assert.Equal(PreToolUseHook.DenyExitCode, await agent.BeforeAsync("dotnet test x;ls", "toolu_1"));
        Assert.Equal(PreToolUseHook.AllowExitCode, await Allowed(agent.BeforeAsync(Suite, "toolu_1")));
    }

    [Fact]
    public async Task A_decision_that_hangs_is_a_denial_although_the_hook_may_wait_long_for_a_slot()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        using var never = new ManualResetEventSlim();
        var asked = false;

        var (exit, output) = await HookAsync(
            agent,
            () =>
            {
                never.Wait();
                return PolicyDecision.Allow();
            },
            () =>
            {
                asked = true;
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(1));
        never.Set();

        Assert.Equal(PreToolUseHook.DenyExitCode, exit);
        Assert.Contains("the decision took longer", output, StringComparison.Ordinal);
        Assert.False(asked);
    }

    [Fact]
    public async Task A_hook_that_is_stopped_while_it_waits_blocks_the_call_and_leaves_the_queue()
    {
        var held = await OtherPool();
        await using var agent = Agent("one");
        using var stop = new CancellationTokenSource();
        var hook = agent.BeforeAsync(Suite, "toolu_1", stop.Token);
        await AssertWaits(agent, hook);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Allowed(hook));
        await Wait.UntilAsync(() => !File.Exists(agent.SlotFile("toolu_1.ask")), "the runner to drop the request");

        held.Dispose();
        using var lease = await Wait.ForAsync(OtherPool(), "the slot nobody of this agent took");
    }

    [Fact]
    public async Task A_slot_given_to_a_hook_that_was_stopped_before_the_command_started_is_freed()
    {
        await using var agent = Agent("one");
        using (GateTestSlots.TryHold(agent.SlotFile("toolu_1.alive")))
        {
            File.WriteAllText(agent.SlotFile("toolu_1.ask"), string.Empty);
            await Wait.UntilAsync(() => File.Exists(agent.SlotFile("toolu_1.answer")) && File.ReadAllText(agent.SlotFile("toolu_1.answer")) == AgentTestSlotFiles.Go, "the slot");
        }

        using var lease = await Wait.ForAsync(OtherPool(), "the slot of the hook that was stopped");
    }

    private static async Task<AgentTestSlotOutcome> AskAsync(TestSlotAgent agent, AgentTestSlotTiming timing, TimeSpan step)
    {
        var policy = PolicyJson.Deserialize(File.ReadAllText(Path.Combine(agent.RunDirectory, ClaudeRunFiles.PolicyFileName)));
        var call = PreToolUseHook.ParseCall(TestSlotAgent.Input("PreToolUse", Suite, "toolu_1").ReadToEnd());
        var clock = TestClock.At(new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.Zero));
        var asking = AgentTestSlotRequest.WaitAsync(call, policy, agent.RunDirectory, CancellationToken.None, timing, clock);
        await Wait.UntilAsync(() => asking.IsCompleted, "the hook to go on without a slot", clock, step);
        return await asking;
    }

    [Fact]
    public async Task Without_an_answer_the_run_goes_on_without_a_slot()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);

        // No folder: this runner does not answer at all. With the folder: it did once, and it is gone.
        Assert.Equal(0, await Allowed(agent.BeforeAsync(Suite, "toolu_1")));
        Directory.CreateDirectory(AgentTestSlotFiles.FolderIn(agent.RunDirectory));
        Assert.Equal(AgentTestSlotOutcome.NoAnswer, await AskAsync(agent, AgentTestSlotTiming.Default, TimeSpan.FromSeconds(1)));

        Assert.All(File.ReadAllLines(Path.Combine(agent.RunDirectory, AgentTestSlotRequest.LogFileName)),
            line => Assert.Contains("started without a test slot: nobody answered", line, StringComparison.Ordinal));
    }

    /// <summary>A folder with the name of the taken file: the hook cannot write the file until it is gone.</summary>
    private static string BlockTaken(TestSlotAgent agent) => Directory.CreateDirectory(agent.SlotFile("toolu_1.taken")).FullName;

    [Fact]
    public async Task A_slot_whose_taken_file_cannot_be_written_is_not_counted_as_taken()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        Directory.CreateDirectory(AgentTestSlotFiles.FolderIn(agent.RunDirectory));
        File.WriteAllText(agent.SlotFile("toolu_1.answer"), AgentTestSlotFiles.Go);
        var blocked = BlockTaken(agent);

        Assert.Equal(AgentTestSlotOutcome.NoAnswer, await AskAsync(agent, AgentTestSlotTiming.Default, TimeSpan.FromSeconds(1)));
        Assert.Empty(Directory.GetFiles(AgentTestSlotFiles.FolderIn(agent.RunDirectory), "*.tmp"));

        Directory.Delete(blocked);
        Assert.Equal(AgentTestSlotOutcome.Granted, await AskAsync(agent, AgentTestSlotTiming.Default, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task A_hook_keeps_its_slot_until_the_taken_file_is_written_and_then_allows_the_call()
    {
        await using var agent = Agent("one");
        var blocked = BlockTaken(agent);
        var hook = agent.BeforeAsync(Suite, "toolu_1");
        await Wait.UntilAsync(() => AgentTestSlotFiles.Go == ReadAnswer(agent), "the slot");
        var other = OtherPool();
        Assert.False(other.IsCompleted);

        Directory.Delete(blocked);
        Assert.Equal(PreToolUseHook.AllowExitCode, await Allowed(hook));
        Assert.True(File.Exists(agent.SlotFile("toolu_1.taken")));
        Assert.False(other.IsCompleted);

        await agent.AfterAsync(Suite, "toolu_1");
        using var lease = await Wait.ForAsync(other, "the slot of the command that ended");
    }

    private static string? ReadAnswer(TestSlotAgent agent)
    {
        try
        {
            return File.ReadAllText(agent.SlotFile("toolu_1.answer"));
        }
        catch (IOException)
        {
            return null;
        }
    }

    [Fact]
    public async Task The_longest_wait_ends_without_a_slot()
    {
        using var held = await OtherPool();
        await using var agent = Agent("one");

        var timing = AgentTestSlotTiming.Default with { NoAnswer = TimeSpan.FromDays(300) };
        Assert.Equal(AgentTestSlotOutcome.WaitedTooLong, await AskAsync(agent, timing, TimeSpan.FromMinutes(30)));
    }

    [Fact]
    public async Task A_slot_folder_that_cannot_be_used_does_not_stop_the_run()
    {
        File.WriteAllText(SlotFolder, "a file, not a folder");
        await using var agent = Agent("one");

        Assert.Equal(0, await Allowed(agent.BeforeAsync(Suite, "toolu_1")));
    }

    [Fact]
    public async Task A_run_folder_that_cannot_hold_the_requests_leaves_the_runs_without_a_limit()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        File.WriteAllText(AgentTestSlotFiles.FolderIn(agent.RunDirectory), "a file, not a folder");
        var lines = new List<string>();

        Assert.Null(AgentTestSlotServer.Start(agent.RunDirectory, agent.Slots, 1, log: lines.Add));
        Assert.Single(lines);
        Assert.Equal(0, await Allowed(agent.BeforeAsync(Suite, "toolu_1")));
    }

    [Fact]
    public void The_wait_does_not_make_a_test_run_slow()
    {
        var policy = new ToolPolicy(Core.Config.AgentRole.Implementer, _dir, [], [], [], [], 10, "count", GuardedTestCommand: Suite);
        var state = Path.Combine(_dir, TestRunGuard.FileName);
        var now = new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
        var call = PreToolUseHook.ParseCall(TestSlotAgent.Input("PreToolUse", Suite, "toolu_1").ReadToEnd());

        // Each run waits for an hour and takes a minute.
        for (var run = 0; run <= TestRunGuard.SlowRunsAllowed + 1; run++)
        {
            Assert.Null(TestRunGuard.Check(call, policy, state, now, allowed: true));
            now += TimeSpan.FromHours(1);
            TestRunGuard.StartsNow(state, now);
            now += TimeSpan.FromMinutes(1);
        }
    }

    [Fact]
    public async Task The_hook_counts_the_time_of_a_test_run_from_the_end_of_its_wait()
    {
        var held = await OtherPool();
        await using var agent = Agent("one");
        var run = agent.BeforeAsync(Suite, "toolu_1");
        await AssertWaits(agent, run);
        var file = Assert.Single(Directory.GetFiles(_dir, TestRunGuard.FileName, SearchOption.AllDirectories));
        System.Text.Json.Nodes.JsonNode State() => System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;

        // As if the call had asked an hour ago.
        var state = State();
        state["Started"] = state["Started"]!.GetValue<DateTimeOffset>() - TimeSpan.FromHours(1);
        File.WriteAllText(file, state.ToJsonString());
        held.Dispose();
        Assert.Equal(0, await Allowed(run));

        Assert.Equal(0, await Allowed(agent.BeforeAsync("dotnet build", "toolu_2")));
        Assert.Equal(0, State()["Slow"]!.GetValue<int>());
    }

    [Fact]
    public async Task Only_a_run_with_slots_gets_the_long_hook_limit_and_the_hooks_after_a_command()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        System.Text.Json.JsonElement Hooks() =>
            System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(agent.RunDirectory, ClaudeRunFiles.SettingsFileName))).RootElement.GetProperty("hooks");
        static System.Text.Json.JsonElement Only(System.Text.Json.JsonElement hooks, string name) => hooks.GetProperty(name)[0].GetProperty("hooks")[0];

        var before = Only(Hooks(), "PreToolUse");
        Assert.Equal("block", before.GetProperty("onFailure").GetString());
        Assert.True(before.GetProperty("timeout").GetInt32() >= PreToolUseHook.DecisionLimit.TotalSeconds + AgentTestSlotTiming.Default.MaxWait.TotalSeconds);
        foreach (var name in new[] { "PostToolUse", "PostToolUseFailure" })
        {
            // ADR 0299: a hook that only records never stops a run.
            Assert.False(Only(Hooks(), name).TryGetProperty("onFailure", out _));
            Assert.Contains("hook post-tool-use --policy", Only(Hooks(), name).GetProperty("command").GetString(), StringComparison.Ordinal);
            Assert.Equal("Bash", Hooks().GetProperty(name)[0].GetProperty("matcher").GetString());
        }

        ClaudeRunFileWriter.Write(agent.Request, agent.Options with { TestSlots = null });
        Assert.Equal("PreToolUse", Assert.Single(Hooks().EnumerateObject()).Name);
        Assert.Equal(agent.Options.HookTimeoutSeconds, Only(Hooks(), "PreToolUse").GetProperty("timeout").GetInt32());
        Assert.Null(PolicyJson.Deserialize(File.ReadAllText(Path.Combine(agent.RunDirectory, ClaudeRunFiles.PolicyFileName))).TestSlotCommand);
    }
}
