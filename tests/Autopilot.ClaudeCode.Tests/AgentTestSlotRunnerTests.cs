using Autopilot.ClaudeCode.TestSlots;
using Autopilot.Core;
using Autopilot.Core.Facts;
using Autopilot.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>ADR 0343: the runner holds the slot for its agent. A shell script stands in for Claude Code, and the test calls the hooks.</summary>
public sealed class AgentTestSlotRunnerTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

    private readonly string _dir = TestData.NewTempDirectory();
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2027, 1, 2, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Windows lets go of the files of a stopped process a moment later.
        }
    }

    private string SlotFolder => Path.Combine(_dir, GateTestSlots.FolderName);

    private string StopFile => Path.Combine(_dir, "stop.txt");

    private Task<IDisposable> OtherPool() => new GateTestSlots(SlotFolder, TimeSpan.FromMilliseconds(20)).AcquireAsync(1, null, CancellationToken.None);

    /// <summary>The agent process: it lives until the stop file is there, then prints the result of a good run.</summary>
    private Task<AgentRunResult> RunAsync(TestSlotAgent agent, CancellationToken ct)
    {
        bool windows = OperatingSystem.IsWindows();
        const string Result = """{"type":"result","subtype":"success","is_error":false,"result":"done","num_turns":1}""";
        string script = Path.Combine(_dir, windows ? "agent.cmd" : "agent.sh");
        File.WriteAllText(script, windows
            ? $"@echo off\r\n:again\r\nif exist \"{StopFile}\" goto end\r\nping -n 2 127.0.0.1 >nul\r\ngoto again\r\n:end\r\necho {Result}\r\n"
            : $"while [ ! -f '{StopFile}' ]; do sleep 0.1; done\necho '{Result}'\n");
        var options = agent.Options with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            Timeout = Limit,
            Clock = _clock,
            GetEnvironmentVariable = name => name == "CLAUDE_CONFIG_DIR" ? Path.Combine(_dir, "claude-config") : null,
            ConfigureProcess = info =>
            {
                info.FileName = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
                info.ArgumentList.Clear();
                if (windows)
                {
                    info.ArgumentList.Add("/c");
                }

                info.ArgumentList.Add(script);
            },
        };
        return Task.Run(() => new ClaudeCodeRunner(options).RunAsync(agent.Request with { TestSlotWait = agent.Waiting }, ct), CancellationToken.None);
    }

    private static Task Started(TestSlotAgent agent) =>
        Wait.UntilAsync(() => Directory.Exists(AgentTestSlotFiles.FolderIn(agent.RunDirectory)), "the runner to answer requests");

    [Fact]
    public async Task An_agent_that_waits_longer_than_its_time_limit_is_not_stopped()
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        var held = await OtherPool();
        var run = RunAsync(agent, CancellationToken.None);
        await Started(agent);
        _clock.Advance(Limit / 2);

        var hook = agent.BeforeAsync(TestSlotAgent.Suite, "toolu_1");
        await Wait.ForAsync(Task.WhenAny(agent.Waits, hook, run), "the agent to wait for a slot");
        Assert.True(agent.Waits.IsCompleted);
        _clock.Advance(Limit * 10);
        held.Dispose();
        Assert.Equal(0, await Wait.ForAsync(hook, "the slot"));

        // The time it worked still counts: a little less than the limit in all.
        _clock.Advance(Limit / 3);
        File.WriteAllText(StopFile, string.Empty);
        var result = await Wait.ForAsync(run, "the end of the run");
        Assert.True(result.Succeeded, result.Error);
    }

    [Theory]
    [InlineData("ends")]
    [InlineData("is stopped")]
    [InlineData("runs out of its time")]
    public async Task The_slot_is_freed_when_the_agent_process(string how)
    {
        await using var agent = new TestSlotAgent(_dir, "one", SlotFolder, serve: false);
        using var stop = new CancellationTokenSource();
        var run = RunAsync(agent, stop.Token);
        await Started(agent);
        Assert.Equal(0, await Wait.ForAsync(agent.BeforeAsync(TestSlotAgent.Suite, "toolu_1"), "the slot"));
        var other = OtherPool();
        Assert.False(other.IsCompleted);

        // No hook after the command and no further tool call: only the end of the process says that the command is over.
        switch (how)
        {
            case "ends":
                File.WriteAllText(StopFile, string.Empty);
                Assert.True((await Wait.ForAsync(run, "the end of the run")).Succeeded);
                break;
            case "is stopped":
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Wait.ForAsync(run, "the end of the run"));
                break;
            default:
                _clock.Advance(Limit);
                Assert.Equal(AgentFailureKind.Timeout, (await Wait.ForAsync(run, "the end of the run")).Kind);
                break;
        }

        using var lease = await Wait.ForAsync(other, "the slot of the agent that is gone");
    }

    [Fact]
    public void Waits_that_overlap_stop_the_time_once()
    {
        using var deadline = new AgentRunDeadline(Limit, _clock);
        var first = deadline.Pause();
        var second = deadline.Pause();
        _clock.Advance(Limit);
        first.Dispose();
        first.Dispose();
        _clock.Advance(Limit);
        Assert.False(deadline.Token.IsCancellationRequested);

        second.Dispose();
        _clock.Advance(Limit - TimeSpan.FromSeconds(1));
        Assert.False(deadline.Token.IsCancellationRequested);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(deadline.Token.IsCancellationRequested);
    }
}
