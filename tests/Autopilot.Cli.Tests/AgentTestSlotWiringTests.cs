using System.Diagnostics;
using System.Text.Json;
using Autopilot.ClaudeCode;
using Autopilot.ClaudeCode.TestSlots;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.TestSupport;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0343: agents and gates of a project share the slots, the pool slot shows the wait, and the real hook program waits.</summary>
public sealed class AgentTestSlotWiringTests
{
    private const string Suite = "dotnet test App.slnx";

    private sealed class NoFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    [Fact]
    public async Task The_agents_and_the_gate_of_a_project_take_the_same_slots()
    {
        using var temp = new TempFolder();
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.txt"] = "a" });
        var workspace = new Autopilot.Core.Workspace.Workspace(temp.Combine("workspace"));
        var config = new AutopilotConfig { Gate = new GateConfig { MaxConcurrentTestSteps = 3 } };
        var context = new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null);

        var options = ProjectServices.RunnerOptions(context, config, workspace);

        Assert.Same(ProjectServices.CreateFacts(repo.Git, config, repo.WorktreeRoot, repo.Root, temp.Combine("data"), workspace).TestSlots, options.TestSlots);
        Assert.Equal(3, options.MaxConcurrentTestSteps);
        Assert.EndsWith(" hook post-tool-use", options.PostHookCommand, StringComparison.Ordinal);
        Assert.EndsWith(" hook pre-tool-use", options.HookCommand, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task The_pool_slot_shows_that_the_agent_waits_and_the_wait_is_not_the_tasks_time()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var scripted = PipelineTests.ScriptedRunner(reviewerAsksForChanges: false);
        var steps = new List<GateStepNote?>();
        var waits = new List<(string Id, DateTimeOffset Since)>();
        string? shown = null;
        var suites = new List<string?>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            suites.Add(request.TestSlotCommand);
            if (request.Role == AgentRole.Implementer)
            {
                using (request.TestSlotWait!())
                {
                    var step = steps[^1]!;
                    shown = PoolSlotText.Describe(new PoolSlot("001", "running", null, step.Since, "build", Step: step), step.Since.AddMinutes(12));
                }
            }

            return scripted.RunAsync(request, CancellationToken.None).GetAwaiter().GetResult();
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = PipelineTests.Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new NoFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        })
        {
            StepReporter = (_, note) => steps.Add(note),
            GateWaited = (id, since, _) => waits.Add((id, since)),
        };

        await pipeline.TriageAsync("001", CancellationToken.None);
        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.NotEqual(ImplementOutcome.Failed, result.Outcome);
        Assert.Equal($"build: {GateTestSlots.StepName}, 12 min", shown);
        Assert.Null(steps[1]);
        Assert.Equal(("001", steps[0]!.Since), Assert.Single(waits));
        Assert.All(suites, suite => Assert.Equal("echo test", suite));
    }

    private static string RunFolder(TempFolder temp)
    {
        var request = new AgentRunRequest(
            AgentRole.Implementer, Directory.CreateDirectory(temp.Combine("wt")).FullName, "system", "prompt", RoleConfig.ImplementerDefault,
            ["src/**"], null, temp.Combine("run"), ConfiguredCommands: [Suite], TestSlotCommand: Suite);
        ClaudeRunFileWriter.Write(request, new ClaudeCodeRunnerOptions { HookCommand = "hook", TestSlots = new GateTestSlots(temp.Combine("slots")) });
        return request.RunDirectory;
    }

    private static string Input(string hook) =>
        JsonSerializer.Serialize(new { hook_event_name = hook, tool_name = "Bash", tool_input = new { command = Suite }, tool_use_id = "toolu_1" });

    /// <summary>The real hook program in its own process, as Claude Code starts it.</summary>
    private static async Task<Process> StartHookAsync(string runFolder)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "autopilot.exe" : "autopilot"))
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in new[] { "hook", "pre-tool-use", "--policy", Path.Combine(runFolder, ClaudeRunFiles.PolicyFileName) })
        {
            info.ArgumentList.Add(argument);
        }

        var process = Process.Start(info)!;
        await process.StandardInput.WriteAsync(Input("PreToolUse"));
        process.StandardInput.Close();
        return process;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_hook_program_waits_for_the_slot_and_leaves_the_queue_when_it_is_killed(bool killed)
    {
        using var temp = new TempFolder();
        var runFolder = RunFolder(temp);
        GateTestSlots Pool() => new(temp.Combine("slots"), TimeSpan.FromMilliseconds(20));
        var held = await Pool().AcquireAsync(1, null, CancellationToken.None);
        var waits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = AgentTestSlotServer.Start(runFolder, Pool(), 1, () =>
        {
            waits.TrySetResult();
            return new MemoryStream();
        })!;

        using var hook = await StartHookAsync(runFolder);
        var exit = hook.WaitForExitAsync();
        await Wait.ForAsync(Task.WhenAny(waits.Task, exit), "the hook program to ask for a slot");
        Assert.True(waits.Task.IsCompleted);
        Assert.False(hook.HasExited);

        if (killed)
        {
            hook.Kill();
            await Wait.ForAsync(exit, "the end of the hook program");
            held.Dispose();
            using var free = await Wait.ForAsync(Pool().AcquireAsync(1, null, CancellationToken.None), "the slot the killed hook does not need");
            return;
        }

        held.Dispose();
        await Wait.ForAsync(exit, "the hook program to let the command start");
        Assert.Equal(0, hook.ExitCode);
        var next = Pool().AcquireAsync(1, null, CancellationToken.None);
        Assert.False(next.IsCompleted);

        // The hook after the command, through the command line: it says nothing and always succeeds.
        var output = new StringWriter();
        string[] after = ["hook", "post-tool-use", "--policy", Path.Combine(runFolder, ClaudeRunFiles.PolicyFileName)];
        Assert.Equal(0, await CliApp.RunAsync(after, new CliContext(new StringReader("not json"), output, output)));
        Assert.False(next.IsCompleted);
        Assert.Equal(0, await CliApp.RunAsync(after, new CliContext(new StringReader(Input("PostToolUse")), output, output)));
        Assert.Equal(string.Empty, output.ToString());
        using var lease = await Wait.ForAsync(next, "the slot of the command that ended");
    }
}
