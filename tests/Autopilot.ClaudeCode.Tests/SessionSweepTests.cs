using Autopilot.Core;
using Autopilot.Core.Pipeline;
using Microsoft.Data.Sqlite;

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

    /// <summary>Records of an Autopilot process that is gone: no process has its id.</summary>
    private ClaudeSessionRecords DeadOwner => new(Records.Folder, () => (int.MaxValue, null));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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
        Age(config, id);
    }

    /// <summary>Makes the transcript older than the hour in which a sweep leaves it alone.</summary>
    private static void Age(string config, string id) =>
        File.SetLastWriteTimeUtc(Path.Combine(Slug(config), id + ".jsonl"), TimeProvider.System.GetUtcNow().AddHours(-2).UtcDateTime);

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
        DeadOwner.Begin(orphan, Config);
        Records.AddOwner(orphan, Environment.ProcessId);

        await Runner().RunAsync(Request(), CancellationToken.None);

        Assert.True(Stored(Config, orphan));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void On_linux_a_process_id_taken_by_another_process_does_not_keep_the_session(bool sameBoot)
    {
        if (!OperatingSystem.IsLinux()) return;

        // Same id, but a start of 1 tick after this boot, or another boot: certainly not the recorded process.
        string boot = sameBoot ? File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim() : "another-boot";
        string id = Guid.NewGuid().ToString();
        Seed(Config, id);
        new ClaudeSessionRecords(Records.Folder, () => (Environment.ProcessId, boot + "/1")).Begin(id, Config);

        Records.Sweep();

        Assert.False(Stored(Config, id));
    }

    [Fact]
    public async Task A_record_whose_run_folder_is_gone_keeps_its_session()
    {
        string kept = Guid.NewGuid().ToString();
        Seed(Config, kept);
        await Checkpoint(kept);
        DeadOwner.Begin(kept, Config, RunFolder);
        Directory.Move(Path.Combine(_dir, "task"), Path.Combine(_dir, "moved"));

        Records.Sweep();

        Assert.True(Stored(Config, kept));
        Assert.True(Records.Has(kept));
    }

    [Fact]
    public async Task A_resumable_session_survives_a_project_rename_and_is_swept_once_its_checkpoint_drops_it()
    {
        var workspace = new Autopilot.Core.Workspace.Workspace(Path.Combine(_dir, "ws"));
        string repo = Path.Combine(_dir, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new Autopilot.Core.Workspace.ProjectRegistry(workspace).Add(new Autopilot.Core.Workspace.NewProject("old-key", repo));
        string runFolder = Path.Combine(workspace.ProjectFolder("old-key"), "out", "runs", "1");
        string kept = Guid.NewGuid().ToString();
        Seed(Config, kept);
        await (new RunCheckpoint("hash") { Session = new AgentSession("implement", kept) }).SaveAsync(runFolder);
        DeadOwner.Begin(kept, Config, runFolder);

        new Autopilot.Core.Workspace.ProjectRename(workspace).Apply("old-key", "new-key");
        SqliteConnection.ClearAllPools();
        Records.Sweep();
        Assert.True(Stored(Config, kept));

        await (new RunCheckpoint("hash")).SaveAsync(Path.Combine(workspace.ProjectFolder("new-key"), "out", "runs", "1"));
        Records.Sweep();
        Assert.False(Stored(Config, kept));
    }

    [Fact]
    public async Task A_live_process_whose_start_time_differs_is_not_swept_when_it_cannot_be_told_apart()
    {
        string alive = Guid.NewGuid().ToString();
        Seed(Config, alive);
        new ClaudeSessionRecords(Records.Folder, () => (Environment.ProcessId, null)).Begin(alive, Config);

        await Runner().RunAsync(Request(), CancellationToken.None);

        Assert.True(Stored(Config, alive));
    }

    [Theory]
    [InlineData("""{"ConfigFolders":[null],"CheckpointFolder":null,"Owners":[]}""")]
    [InlineData("""{"ConfigFolders":["/nowhere"],"CheckpointFolder":null,"Owners":[null]}""")]
    [InlineData("""{"ConfigFolders":[""],"CheckpointFolder":null,"Owners":[]}""")]
    [InlineData("""{"ConfigFolders":null,"CheckpointFolder":null,"Owners":null}""")]
    [InlineData("not json")]
    public async Task A_broken_record_neither_stops_a_run_nor_deletes_anything(string content)
    {
        string id = Guid.NewGuid().ToString();
        Seed(Config, id);
        Directory.CreateDirectory(Records.Folder);
        File.WriteAllText(Path.Combine(Records.Folder, id + ".json"), content);

        var result = await Runner().RunAsync(Request(), CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(Stored(Config, id));
    }

    [Fact]
    public async Task A_run_whose_own_record_became_unreadable_still_deletes_its_session()
    {
        string? id = null;
        var runner = Runner((s, _) =>
        {
            id = s;
            File.WriteAllText(Path.Combine(Records.Folder, s + ".json"), "not json");
        });

        await runner.RunAsync(Request(), CancellationToken.None);

        Assert.False(Stored(Config, id!));
        Assert.False(Records.Has(id!));
    }

    [Fact]
    public void A_sweep_tries_a_stuck_session_once_and_logs_that_failure_once()
    {
        string stuck = Guid.NewGuid().ToString();
        Directory.CreateDirectory(Path.Combine(Slug(Config), stuck + ".jsonl"));
        DeadOwner.Begin(stuck, Config);
        int pauses = 0;

        Records.Sweep(_log.Add, _ => pauses++);
        Records.Sweep(_log.Add, _ => pauses++);

        Assert.Equal(0, pauses);
        Assert.Contains(stuck, Assert.Single(_log), StringComparison.Ordinal);
        Assert.True(Records.Has(stuck));
    }

    [Fact]
    public void A_session_written_in_the_last_hour_waits_for_a_later_sweep()
    {
        string resumedByHand = Guid.NewGuid().ToString();
        Seed(Config, resumedByHand);
        DeadOwner.Begin(resumedByHand, Config);
        File.SetLastWriteTimeUtc(Path.Combine(Slug(Config), resumedByHand + ".jsonl"), TimeProvider.System.GetUtcNow().AddMinutes(-30).UtcDateTime);

        Records.Sweep();
        Assert.True(Stored(Config, resumedByHand));
        Assert.True(Records.Has(resumedByHand));

        Age(Config, resumedByHand);
        Records.Sweep();
        Assert.False(Stored(Config, resumedByHand));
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
