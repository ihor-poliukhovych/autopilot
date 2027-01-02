using System.Text.Json;
using Autopilot.ClaudeCode.Hooks;
using Autopilot.ClaudeCode.TestSlots;
using Autopilot.Core.Facts;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>
/// One agent of one pool, as the hook sees it: a run folder with the policy the runner writes, and the real hooks before and
/// after a shell command. It has its own <see cref="GateTestSlots"/>, so two of them share only the slot folder, as two pool processes do.
/// </summary>
internal sealed class TestSlotAgent : IAsyncDisposable
{
    public const string Suite = "dotnet test App.slnx";

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);
    private readonly TaskCompletionSource _waits = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="serve">Whether the runner answers. The runner tests bring their own.</param>
    public TestSlotAgent(string root, string name, string slotFolder, bool serve = true)
    {
        Slots = new GateTestSlots(slotFolder, Poll);
        WorkingDirectory = Directory.CreateDirectory(Path.Combine(root, name, "wt")).FullName;
        RunDirectory = Path.Combine(root, name, "run");
        Options = TestData.Options() with { TestSlots = Slots, PostHookCommand = "\"/tools/autopilot\" hook post-tool-use" };
        Request = TestData.Request(workingDirectory: WorkingDirectory, runDirectory: RunDirectory) with
        {
            ConfiguredCommands = ["dotnet build", Suite],
            GuardedTestCommand = Suite,
            TestSlotCommand = Suite,
        };
        ClaudeRunFileWriter.Write(Request, Options);
        Server = serve ? AgentTestSlotServer.Start(RunDirectory, Slots, 1, Waiting, poll: Poll) : null;
    }

    public GateTestSlots Slots { get; }

    public string WorkingDirectory { get; }

    public string RunDirectory { get; }

    public ClaudeCodeRunnerOptions Options { get; }

    public Core.AgentRunRequest Request { get; }

    public AgentTestSlotServer? Server { get; }

    /// <summary>Completes when a request of this agent has to wait for a slot.</summary>
    public Task Waits => _waits.Task;

    public string SlotFile(string file) => Path.Combine(AgentTestSlotFiles.FolderIn(RunDirectory), file);

    public IDisposable Waiting()
    {
        _waits.TrySetResult();
        return new MemoryStream();
    }

    /// <summary>The hook before a shell command; the exit code, 0 for a call that may start.</summary>
    public Task<int> BeforeAsync(string command, string id, CancellationToken ct = default) =>
        Task.Run(() => PreToolUseHook.RunAsync(Path.Combine(RunDirectory, ClaudeRunFiles.PolicyFileName), Input("PreToolUse", command, id), new StringWriter(), new StringWriter(), ct));

    /// <summary>The hook after a shell command.</summary>
    public Task<int> AfterAsync(string command, string id, string hook = "PostToolUse") =>
        PostToolUseHook.RunAsync(Path.Combine(RunDirectory, ClaudeRunFiles.PolicyFileName), Input(hook, command, id));

    public static StringReader Input(string hook, string command, string id) =>
        new(JsonSerializer.Serialize(new { hook_event_name = hook, tool_name = "Bash", tool_input = new { command }, tool_use_id = id }));

    public ValueTask DisposeAsync() => Server?.DisposeAsync() ?? ValueTask.CompletedTask;
}
