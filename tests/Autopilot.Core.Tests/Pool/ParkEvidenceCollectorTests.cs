using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests;

/// <summary>What code reads from a run folder and from git about a failed task, with logs shaped like real runs.</summary>
public sealed class ParkEvidenceCollectorTests : IDisposable
{
    private const string UpdateTest = "App.Tests.UpdateApiTests.Update_starts_while_the_pool_runs";
    private const string FlakyTest = "App.Tests.PerformanceTests.Home_is_fast";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "ap-evidence-" + Guid.NewGuid().ToString("N")[..8]);
    private string _repo = string.Empty;
    private string _run = string.Empty;
    private string _base = string.Empty;
    private AutopilotConfig _config = new() { Commands = new CommandsConfig { Test = "dotnet test App.slnx" } };

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await GitClient.RunAsync(_repo, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    private static void Write(string root, string path, string text)
    {
        var full = Path.Combine([root, .. path.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private async Task CommitAsync(string message, params (string Path, string Text)[] files)
    {
        foreach (var (path, text) in files)
        {
            Write(_repo, path, text);
        }

        await GitAsync("add", "--all");
        await GitAsync("commit", "-q", "-m", message);
    }

    // main has the first commit; the task branch autopilot/321 changes the given files on top of it.
    private async Task CreateAsync(params (string Path, string Text)[] taskChanges)
    {
        _repo = Path.Combine(_temp, "repo");
        _run = Path.Combine(_temp, "runs", "20261201-321");
        Directory.CreateDirectory(_repo);
        Directory.CreateDirectory(_run);
        await GitAsync("init", "-q", "-b", "main");
        await GitAsync("config", "user.name", "t");
        await GitAsync("config", "user.email", "t@example.com");
        await GitAsync("config", "commit.gpgsign", "false");
        await CommitAsync("init",
            ("src/Update.cs", "class Update { }\n"),
            ("tests/UpdateApiTests.cs", "class UpdateApiTests\n{\n    public void Update_starts_while_the_pool_runs() { }\n}\n"),
            ("tests/PerformanceTests.cs", "class PerformanceTests\n{\n    public void Home_is_fast() { }\n}\n"),
            ("tests/TmpDump.cs", "class TmpDump { }\n"),
            ("DECISIONS.md", "# Decisions\n"),
            ("AGENTS.md", "# Agents\n"));
        _base = await GitAsync("rev-parse", "HEAD");
        await GitAsync("checkout", "-q", "-b", "autopilot/321");
        await CommitAsync("task", taskChanges.Length > 0 ? taskChanges : [("src/Feature.cs", "class Feature { }\n")]);
        await GitAsync("checkout", "-q", "main");
        Write(_run, "base.txt", "main " + _base);
    }

    private ParkEvidenceCollector Collector(Func<string, string, CancellationToken, Task<ProcessResult>>? run = null) =>
        new(new GitClient(_repo), _config, () => "main", Path.Combine(_temp, "worktrees")) { RunCommand = run };

    private Task<ParkEvidence> CollectAsync() => Collector().CollectAsync("321", _run, CancellationToken.None);

    private void SliceFailed(params string[] failedAgain)
    {
        Write(_run, "REJECTED.md", "# Rejected\n\nSlice 1 of 2 failed its tests: output in slice-1-test.txt\n");
        Write(_run, "slice-1-test.txt",
            $"  Failed {FlakyTest} [1 s]\n  Failed {UpdateTest} [2 s]\n2 failed; running them once more alone:\n"
            + string.Concat(failedAgain.Select(t => $"  Failed {t} [12 s]\n  Error Message:\n   Assert.Contains() Failure: Sub-string not found\n  Stack Trace:\n   at {t}()\n")));
    }

    [Fact]
    public async Task A_test_that_failed_again_alone_comes_with_the_later_fix_of_its_file()
    {
        await CreateAsync();
        await CommitAsync("fix(update): wait for the pool", ("tests/UpdateApiTests.cs", "class UpdateApiTests\n{\n    public void Update_starts_while_the_pool_runs() { /* waits */ }\n}\n"));
        SliceFailed(UpdateTest);
        Write(Path.Combine(_temp, "runs", "other"), "slice-1-flaky.txt", $"flaky, passed when run again alone: {UpdateTest}, {FlakyTest}\n");

        var evidence = await CollectAsync();

        var fact = Assert.Single(evidence.FailedTests);
        Assert.Equal(UpdateTest, fact.Name);
        Assert.Equal("   Assert.Contains() Failure: Sub-string not found", fact.Message);
        Assert.False(fact.ChangedByTask);
        Assert.Equal("fix(update): wait for the pool", Assert.Single(fact.LaterCommits).Subject);
        Assert.Equal(1, fact.FlakyElsewhere);
        Assert.Empty(evidence.Blocked);
        Assert.False(evidence.HighRisk);
    }

    [Fact]
    public async Task A_test_file_the_task_changed_counts_as_its_own_and_findings_and_risk_are_read()
    {
        await CreateAsync(("tests/UpdateApiTests.cs", "class UpdateApiTests { }\n"));
        SliceFailed(UpdateTest);
        File.AppendAllText(Path.Combine(_run, "REJECTED.md"), "\n## Reviewer findings\n- The default pipeline is lost.\n- No test.\n\n## Next\n- not a finding\n");
        Write(_run, "gate.json", """{"highRisk":true}""");

        var evidence = await CollectAsync();

        Assert.True(Assert.Single(evidence.FailedTests).ChangedByTask);
        Assert.Equal(["The default pipeline is lost.", "No test."], evidence.ReviewFindings);
        Assert.True(evidence.HighRisk);
    }

    [Fact]
    public async Task Without_a_base_commit_a_failed_test_counts_as_the_tasks_own()
    {
        await CreateAsync();
        SliceFailed(UpdateTest);
        File.Delete(Path.Combine(_run, "base.txt"));

        Assert.True(Assert.Single((await CollectAsync()).FailedTests).ChangedByTask);
    }

    private void Implementer(int number, string answer, params string[] denied)
    {
        var folder = Path.Combine(_run, number + "-implementer");
        Write(folder, "claude-stdout.json", JsonSerializer.Serialize(new { result = answer }));
        Write(folder, "hook-log.jsonl", string.Concat(denied.Select(d => JsonSerializer.Serialize(new { decision = "deny", reason = d }) + "\n")));
    }

    [Fact]
    public async Task Refused_writes_the_last_answer_still_names_are_blocked_files()
    {
        await CreateAsync();
        Implementer(1, "first round", "'AGENTS.md' is outside the writable paths", "shell command 'git rm -f tests/TmpDump.cs' is not on the allowed list");
        Implementer(2, "I could not change AGENTS.md or delete TmpDump.cs, DECISIONS.md needs its record too, and so does 0063-rules.md.",
            "'notes.txt' is outside the writable paths", "'src/Feature.cs' is protected and cannot be written");
        // A bare name in a review that is not a file at the root (it shortens a file in some folder) is not reported.
        Write(_run, "REJECTED.md", "## Reviewer findings\n- DECISIONS.md has no record for this change.\n- 0063-rules.md breaks the numbering.\n");

        var blocked = (await CollectAsync()).Blocked;

        // notes.txt was tried but the last answer does not name it; src/Feature.cs the branch did write.
        Assert.Equal(["AGENTS.md", "DECISIONS.md", "delete tests/TmpDump.cs"], blocked.Select(b => b.ToString()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_file_that_may_be_written_now_is_not_blocked()
    {
        await CreateAsync();
        Implementer(1, "DECISIONS.md and TmpDump.cs are left.", "'DECISIONS.md' is outside the writable paths",
            "shell command 'rm tests/TmpDump.cs' is not on the allowed list");
        _config = _config with
        {
            WritablePaths = ["src/**", "tests/**", "DECISIONS.md"],
            Roles = _config.Roles with { Implementer = _config.Roles.Implementer with { AllowedCommands = ["git rm"] } },
        };

        Assert.Empty((await CollectAsync()).Blocked);
    }

    // ---------- already done ----------

    private static readonly string[] Criteria = ["The update starts while the pool runs."];

    private static DoneCheck Claim(string file = "src/Update.cs", int line = 1, string test = UpdateTest, bool met = true) =>
        new([new DoneClaim(1, met, file, line, test, met ? string.Empty : "no flag")]);

    // Stands in for dotnet test: writes the result file the real logger would write.
    private static Func<string, string, CancellationToken, Task<ProcessResult>> TestRun(List<string> commands, int passed, int failed) =>
        (command, _, _) =>
        {
            commands.Add(command);
            var folder = command.Split("--results-directory \"")[1].TrimEnd('"');
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "run.trx"),
                $"""<TestRun><ResultSummary><Counters total="{passed + failed}" executed="{passed + failed}" passed="{passed}" failed="{failed}" error="0" notExecuted="0" /></ResultSummary></TestRun>""");
            return Task.FromResult(new ProcessResult(failed == 0 ? 0 : 1, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));
        };

    [Fact]
    public async Task A_proof_with_real_places_and_a_green_test_is_accepted()
    {
        await CreateAsync();
        var commands = new List<string>();

        var proof = await Collector(TestRun(commands, 1, 0)).ProveDoneAsync("335", Criteria, Claim(), CancellationToken.None);

        Assert.True(proof.AllProven, string.Join('\n', proof.Lines));
        Assert.Contains("FullyQualifiedName~" + UpdateTest, Assert.Single(commands));
        Assert.StartsWith("Met: ", proof.Lines[0]);
        Assert.Equal(_base, await GitAsync("rev-parse", "HEAD"));
        Assert.Single((await GitAsync("worktree", "list")).Split('\n'));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 0)]
    public async Task A_test_that_fails_or_does_not_run_proves_nothing(int passed, int failed)
    {
        await CreateAsync();

        var proof = await Collector(TestRun([], passed, failed)).ProveDoneAsync("335", Criteria, Claim(), CancellationToken.None);

        Assert.False(proof.AllProven);
        Assert.Contains("did not all run and pass", proof.Lines[^1]);
    }

    [Theory]
    [InlineData("src/Missing.cs", 1, UpdateTest, true, "is not in the branch")]
    [InlineData("src/Update.cs", 99, UpdateTest, true, "has no line 99")]
    [InlineData("src/Update.cs", 1, "App.Tests.UpdateApiTests.No_such_test", true, "was not found")]
    [InlineData("src/Update.cs", 1, "X.Y\" & del *", true, "no test with a full name")]
    [InlineData("src/Update.cs", 1, UpdateTest, false, "not met: no flag")]
    public async Task A_claim_that_code_cannot_confirm_runs_nothing(string file, int line, string test, bool met, string says)
    {
        await CreateAsync();
        var commands = new List<string>();

        var proof = await Collector(TestRun(commands, 1, 0)).ProveDoneAsync("335", Criteria, Claim(file, line, test, met), CancellationToken.None);

        Assert.False(proof.AllProven);
        Assert.Contains(says, Assert.Single(proof.Lines));
        Assert.Empty(commands);
    }

    // origin/main moves ahead by one commit that adds a file and its test; the local main stays where it was
    // (or gets a commit of its own first, when ownCommit is set).
    private async Task<string> RemoteAheadAsync(bool ownCommit)
    {
        await CreateAsync();
        if (ownCommit)
        {
            await CommitAsync("local only", ("src/Local.cs", "class Local { }\n"));
        }

        await GitAsync("checkout", "-q", "-b", "remote-work", _base);
        await CommitAsync("remote", ("src/Remote.cs", "class Remote { }\n"),
            ("tests/RemoteTests.cs", "class RemoteTests\n{\n    public void Remote_works() { }\n}\n"));
        await GitAsync("update-ref", "refs/remotes/origin/main", await GitAsync("rev-parse", "HEAD"));
        await GitAsync("checkout", "-q", "main");
        await GitAsync("branch", "-D", "remote-work");
        return await GitAsync("rev-parse", "refs/remotes/origin/main");
    }

    [Fact]
    public async Task A_local_base_that_is_only_behind_the_remote_proves_a_file_and_test_that_are_only_on_the_remote()
    {
        var origin = await RemoteAheadAsync(ownCommit: false);
        var claim = new DoneCheck([new DoneClaim(1, true, "src/Remote.cs", 1, "App.Tests.RemoteTests.Remote_works", string.Empty)]);

        var proof = await Collector(TestRun([], 1, 0)).ProveDoneAsync("335", Criteria, claim, CancellationToken.None);

        Assert.True(proof.AllProven, string.Join('\n', proof.Lines));
        Assert.StartsWith("Met: ", proof.Lines[0]);
        Assert.Equal($"origin/main at {origin[..8]}", proof.Read);
        Assert.Contains(proof.Read!, proof.Lines[^1]);
    }

    [Fact]
    public async Task A_local_base_with_commits_of_its_own_is_read_as_triage_chooses()
    {
        await RemoteAheadAsync(ownCommit: true);
        var git = new GitClient(_repo);
        var chosen = (await git.ResolveBaseAsync("main", "origin"))!.Branch.Commit;

        var read = await Collector().ReadBaseAsync("335", CancellationToken.None);

        Assert.Equal(chosen, read!.Commit);
        Assert.Equal((await git.ResolveBranchAsync("main"))!.Commit, chosen);
        var claim = new DoneCheck([new DoneClaim(1, true, "src/Remote.cs", 1, "App.Tests.RemoteTests.Remote_works", string.Empty)]);
        var proof = await Collector(TestRun([], 1, 0)).ProveDoneAsync("335", Criteria, claim, CancellationToken.None);
        Assert.False(proof.AllProven);
        Assert.Contains("is not in the branch", proof.Lines[0]);
    }

    [Fact]
    public async Task The_commit_triage_stored_is_read_when_the_resolved_base_is_older()
    {
        var origin = await RemoteAheadAsync(ownCommit: false);
        await GitAsync("update-ref", "refs/remotes/origin/main", _base);

        var collector = new ParkEvidenceCollector(new GitClient(_repo), _config, () => "main", Path.Combine(_temp, "worktrees"))
        {
            TriageBaseCommit = (_, _) => Task.FromResult<string?>(origin),
        };
        // The resolved base (_base) is an ancestor of what triage read, so the older commit is not read.
        Assert.Equal(origin, (await collector.ReadBaseAsync("335", CancellationToken.None))!.Commit);

        // A stored commit that is not newer than the resolved base is ignored.
        collector = new ParkEvidenceCollector(new GitClient(_repo), _config, () => "main", Path.Combine(_temp, "worktrees"))
        {
            TriageBaseCommit = (_, _) => Task.FromResult<string?>(_base),
        };
        Assert.Equal(_base, (await collector.ReadBaseAsync("335", CancellationToken.None))!.Commit);
    }

    [Fact]
    public async Task Without_criteria_nothing_is_proven()
    {
        await CreateAsync();

        Assert.False((await Collector().ProveDoneAsync("335", [], new DoneCheck([]), CancellationToken.None)).AllProven);
    }
}
