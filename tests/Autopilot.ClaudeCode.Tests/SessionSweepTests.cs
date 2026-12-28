using Autopilot.Core;
using Autopilot.Core.Pipeline;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>ADR 0287: what the runner does with a stored session when the run fails, is stopped, or its process was killed hard.</summary>
public sealed class SessionSweepTests : IDisposable
{
    private readonly string _dir = TestData.NewTempDirectory();

    private readonly List<string> _log = [];

    private string Config => Path.Combine(_dir, "config");

    private string Worktree => Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;

    private string RunFolder => Directory.CreateDirectory(Path.Combine(_dir, "task")).FullName;

    private ClaudeSessionRecords Records => new(Path.Combine(_dir, "ws", ClaudeSessionRecords.FolderName));

    /// <summary>Records of an Autopilot process that is gone: its process id now belongs to a process with another start time.</summary>
    private ClaudeSessionRecords DeadOwner => new(Records.Folder, () => (Environment.ProcessId, 1));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Slug(string config) => Path.Combine(config, "projects", "slug");

    private static void Seed(string config, string id)
    {
        Directory.CreateDirectory(Path.Combine(Slug(config), id, "tool-results"));
        File.WriteAllText(Path.Combine(Slug(config), id + ".jsonl"), "{}");
    }

    private static bool Stored(string config, string id) =>
        File.Exists(Path.Combine(Slug(config), id + ".jsonl")) || Directory.Exists(Path.Combine(Slug(config), id));

    /// <summary>A fake claude that prints <paramref name="json"/>; when it starts, its session exists in the config folder.</summary>
    private ClaudeCodeRunner Runner(Action<string, System.Diagnostics.ProcessStartInfo>? started = null, string? configVariable = null,
        string json = """{"type":"result","subtype":"success","is_error":false,"result":"OK","num_turns":1}""", TimeSpan? timeout = null)
    {
        bool windows = OperatingSystem.IsWindows();
        string answer = Path.Combine(_dir, "answer.json");
        string script = Path.Combine(_dir, windows ? "fake.cmd" : "fake.sh");
        File.WriteAllText(answer, json);
        File.WriteAllText(script, windows ? $"@type \"{answer}\"\r\n" : $"cat \"{answer}\"\n");
        string variable = configVariable ?? Config;
        return new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            Sessions = Records,
            Log = _log.Add,
            Timeout = timeout,
            GetEnvironmentVariable = name => name == "CLAUDE_CONFIG_DIR" ? variable : null,
            ConfigureProcess = info =>
            {
                var given = info.ArgumentList.ToList();
                int at = given.FindIndex(a => a is "--session-id" or "--resume");
                string id = given[at + 1];
                Seed(Path.GetFullPath(variable, info.WorkingDirectory), id);
                started?.Invoke(id, info);
                info.FileName = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
                info.ArgumentList.Clear();
                if (windows)
                {
                    info.ArgumentList.Add("/c");
                }

                info.ArgumentList.Add(script);
            },
        });
    }

    private AgentRunRequest Request(string? sessionId = null) =>
        TestData.Request(workingDirectory: Worktree, runDirectory: Path.Combine(RunFolder, "1-implementer")) with { SessionId = sessionId };

    private Task Checkpoint(string? sessionId) =>
        (new RunCheckpoint("hash") { Session = sessionId is null ? null : new AgentSession("implement", sessionId) }).SaveAsync(RunFolder);

    [Fact]
    public async Task A_session_is_recorded_while_the_run_goes_and_the_record_is_removed_after_the_clean_up()
    {
        string? id = null;
        bool recorded = false;
        var runner = Runner((s, _) => (id, recorded) = (s, Records.Has(s)));

        await runner.RunAsync(Request(), CancellationToken.None);

        Assert.True(recorded);
        Assert.False(Records.Has(id!));
        Assert.False(Stored(Config, id!));
    }

    [Fact]
    public async Task The_next_run_sweeps_the_session_of_a_process_that_was_killed_and_no_unrecorded_one()
    {
        string killed = Guid.NewGuid().ToString();
        string foreign = Guid.NewGuid().ToString();
        Seed(Config, killed);
        Seed(Config, foreign);
        DeadOwner.Begin(killed, Config);

        await Runner().RunAsync(Request(), CancellationToken.None);

        Assert.False(Stored(Config, killed));
        Assert.False(Records.Has(killed));
        Assert.True(Stored(Config, foreign));
    }

    [Fact]
    public async Task The_session_of_a_run_of_a_live_process_is_not_swept()
    {
        string alive = Guid.NewGuid().ToString();
        Seed(Config, alive);
        Records.Begin(alive, Config);

        await Runner().RunAsync(Request(), CancellationToken.None);

        Assert.True(Stored(Config, alive));
        Assert.True(Records.Has(alive));
    }

    [Fact]
    public async Task A_session_whose_claude_process_outlived_its_owner_is_not_swept()
    {
        string orphan = Guid.NewGuid().ToString();
        Seed(Config, orphan);
        var (pid, ticks) = ThisProcess();
        DeadOwner.Begin(orphan, Config);
        Records.AddOwner(orphan, pid, ticks);

        await Runner().RunAsync(Request(), CancellationToken.None);

        Assert.True(Stored(Config, orphan));
    }

    private static (int, long) ThisProcess()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return (process.Id, process.StartTime.ToUniversalTime().Ticks);
    }

    [Fact]
    public async Task A_failed_run_deletes_its_session()
    {
        string? id = null;
        var runner = Runner((s, _) => id = s, json: """{"type":"result","subtype":"success","is_error":true,"result":"boom"}""");

        var result = await runner.RunAsync(Request(), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.False(Stored(Config, id!));
    }

    [Fact]
    public async Task A_run_stopped_by_its_time_limit_deletes_its_session()
    {
        string? id = null;
        var runner = Runner((s, _) => id = s, timeout: TimeSpan.Zero);

        var result = await runner.RunAsync(Request(), CancellationToken.None);

        Assert.Equal(AgentFailureKind.Timeout, result.Kind);
        Assert.False(Stored(Config, id!));
    }

    [Fact]
    public async Task A_cancelled_run_deletes_its_session()
    {
        using var cancel = new CancellationTokenSource();
        string? id = null;
        var runner = Runner((s, _) =>
        {
            id = s;
            cancel.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Request(), cancel.Token));

        Assert.False(Stored(Config, id!));
    }

    [Fact]
    public async Task A_relative_config_folder_is_the_one_the_child_process_sees_from_the_worktree()
    {
        string? id = null;
        var runner = Runner((s, _) => id = s, configVariable: "relative-config");

        await runner.RunAsync(Request(), CancellationToken.None);

        Assert.False(Stored(Path.Combine(Worktree, "relative-config"), id!));
    }

    [Fact]
    public async Task A_callers_session_stays_while_the_checkpoint_holds_it_and_goes_when_the_checkpoint_drops_it()
    {
        string kept = Guid.NewGuid().ToString();
        await Checkpoint(kept);
        var runner = Runner();

        await runner.RunAsync(Request(kept), CancellationToken.None);
        ((IAgentRunner)runner).SweepSessions();
        Assert.True(Stored(Config, kept));

        await Checkpoint(null);
        ((IAgentRunner)runner).SweepSessions();

        Assert.False(Stored(Config, kept));
        Assert.False(Records.Has(kept));
    }

    [Fact]
    public async Task A_replaced_or_deleted_checkpoint_session_is_deleted_at_the_next_run()
    {
        string first = Guid.NewGuid().ToString();
        string second = Guid.NewGuid().ToString();
        var runner = Runner();
        await Checkpoint(first);
        await runner.RunAsync(Request(first), CancellationToken.None);

        await Checkpoint(second);
        await runner.RunAsync(Request(second), CancellationToken.None);
        Assert.False(Stored(Config, first));
        Assert.True(Stored(Config, second));

        RunCheckpoint.Delete(RunFolder);
        await runner.RunAsync(Request(), CancellationToken.None);
        Assert.False(Stored(Config, second));
    }

    [Fact]
    public async Task A_session_of_a_caller_without_a_checkpoint_is_never_deleted()
    {
        string other = Guid.NewGuid().ToString();
        var runner = Runner();

        await runner.RunAsync(Request(other), CancellationToken.None);
        await runner.RunAsync(Request(), CancellationToken.None);

        Assert.True(Stored(Config, other));
    }

    [Fact]
    public async Task A_deletion_that_fails_leaves_one_log_line_and_the_result_as_it_was()
    {
        string? id = null;
        var runner = Runner((s, _) =>
        {
            // A directory where the transcript is expected cannot be deleted as a file, on every system.
            id = s;
            string transcript = Path.Combine(Slug(Config), s + ".jsonl");
            File.Delete(transcript);
            Directory.CreateDirectory(transcript);
        });

        var result = await runner.RunAsync(Request(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Contains(id!, Assert.Single(_log), StringComparison.Ordinal);
        Assert.True(Records.Has(id!));
    }
}
