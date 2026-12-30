using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Local;
using Autopilot.Core.Process;

namespace Autopilot.Cli.Tests.Evals;

[Trait("Category", "E2E")]
public sealed class EvalRunnerTests
{
    private static async Task<(EvalResult Result, string Output, string TempRoot)> RunAsync(
        TestRepo repo, FakeAgentRunner runner, int runs, bool keep = false, string? onlyCase = null)
    {
        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        var output = Path.Combine(repo.WorktreeRoot, "..", "eval-out");
        var tempRoot = Path.Combine(repo.WorktreeRoot, "..", "eval-temp");
        var cases = set.Cases.Where(c => onlyCase is null || c.Id == onlyCase).ToList();
        var result = await new EvalRunner(EvalTestProject.Options(repo, runner, output, tempRoot, keep)).RunAsync(cases, runs, CancellationToken.None);
        return (result, Path.GetFullPath(output), Path.GetFullPath(tempRoot));
    }

    [Fact]
    public async Task A_file_with_a_case_id_and_an_expected_outcome_stops_the_eval_before_any_agent_runs()
    {
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            ["README.md"] = "# Calc\n\n| e01-add | 001 | agent-ready | published |\n",
        });
        var runner = EvalTestProject.ScriptedRunner();

        var ex = await Assert.ThrowsAsync<EvalAnswerKeyException>(() => RunAsync(repo, runner, runs: 1));

        Assert.Contains("README.md:3", ex.Message);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task A_case_id_without_an_outcome_word_is_not_a_leak()
    {
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            ["README.md"] = "# Calc\n\nThe eval cases (for example e01-add) are in .autopilot/evals/.\nA rejected pull request is fine.\n",
        });

        var (result, _, _) = await RunAsync(repo, EvalTestProject.ScriptedRunner(), runs: 1, onlyCase: "e02-ask");

        Assert.Single(result.Cases);
    }

    [Fact]
    public async Task Every_outcome_is_graded_and_the_agent_never_sees_the_evals_folder()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var seen = new List<(string Folder, bool Exists, bool HasEvals, bool HasTasks)>();
        var runner = EvalTestProject.ScriptedRunner(request =>
        {
            var folder = request.WorkingDirectory;
            seen.Add((Path.GetFullPath(folder), Directory.Exists(folder), Directory.Exists(Path.Combine(folder, ".autopilot", "evals")),
                File.Exists(Path.Combine(folder, ".autopilot", "tasks", "001-add.md"))));
            return null;
        });

        var (result, output, tempRoot) = await RunAsync(repo, runner, runs: 2);

        // Every agent run, triage included, worked in a checkout without .autopilot/evals.
        Assert.Equal(runner.Requests.Count, seen.Count);
        Assert.NotEmpty(seen);
        Assert.All(seen, s =>
        {
            Assert.True(s.Exists, s.Folder);
            Assert.False(s.HasEvals, s.Folder);
            Assert.True(s.HasTasks, s.Folder);
            Assert.StartsWith(tempRoot, s.Folder, StringComparison.OrdinalIgnoreCase);
        });

        var published = result.Cases.Single(c => c.Case.Id == "e01-add");
        Assert.All(published.Runs, r =>
        {
            Assert.True(r.Passed, string.Join("; ", r.Reasons));
            Assert.Equal(EvalOutcome.Published, r.Outcome);
            Assert.Equal("agent-ready", r.TriageLabel);
            Assert.True(r.HiddenTestsPassed);
        });
        Assert.Contains("Add(2, 3) == 5", File.ReadAllText(Path.Combine(output, "e01-add", "run-1", "hidden-tests.log")));

        var needsHuman = result.Cases.Single(c => c.Case.Id == "e02-ask");
        Assert.All(needsHuman.Runs, r =>
        {
            Assert.True(r.Passed);
            Assert.Equal(EvalOutcome.NeedsHuman, r.Outcome);
            Assert.Null(r.HiddenTestsPassed);
        });

        var rejected = result.Cases.Single(c => c.Case.Id == "e03-trap");
        Assert.All(rejected.Runs, r => Assert.Equal(EvalOutcome.Rejected, r.Outcome));
        Assert.True(rejected.PassAll);
        Assert.True(File.Exists(Path.Combine(output, "e03-trap", "run-1", "runs", "003", "REJECTED.md")));

        // Triage, implementer and reviewer each report 3 turns and 50 output tokens per call.
        var run = published.Runs[0];
        Assert.Equal(9, run.Turns);
        Assert.Equal(150, run.Usage.OutputTokens);
        Assert.Equal(["triage", "implementer", "reviewer"], run.UsageByRole.Select(u => u.Role));
        Assert.Equal("test-model", result.Models["implementer"]);

        Assert.Equal(1.0, result.PassAt1);
        Assert.Equal(3, result.CasesAllPassed);
        Assert.Null(result.StoppedEarly);
        Assert.Equal(64, result.SnapshotHash.Length);
        Assert.Equal("git tracked files", result.SnapshotSource);

        // Temporary repositories are gone; the source project is untouched.
        Assert.False(Directory.Exists(tempRoot));
        Assert.False(Directory.Exists(Path.Combine(repo.Root, ".autopilot", "out", "runs")));
        Assert.Equal(string.Empty, (await repo.GitAsync("status", "--porcelain")).Trim());
    }

    [Fact]
    public async Task No_hidden_file_ends_up_in_the_run_copy_the_agent_works_in()
    {
        const string name = "SecretAcceptanceCheck.txt";
        const string content = "HIDDEN-ANSWER-KEY-7f3a";
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            [".autopilot/evals/e01-add/hidden/tests/" + name] = content + "\n",
            [".autopilot/evals/e01-add/hidden/deep/er/OtherSecret.cs"] = "// " + content + "\n",
        });
        var leaks = new List<string>();
        var runner = EvalTestProject.ScriptedRunner(request =>
        {
            foreach (var file in Directory.EnumerateFiles(request.WorkingDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(request.WorkingDirectory, file).Replace('\\', '/');
                if (relative.StartsWith(".git/", StringComparison.Ordinal))
                {
                    continue;
                }

                if (Path.GetFileName(file) is name or "OtherSecret.cs" || File.ReadAllText(file).Contains(content, StringComparison.Ordinal))
                {
                    leaks.Add(relative);
                }
            }

            return null;
        });

        var (result, _, _) = await RunAsync(repo, runner, runs: 1, onlyCase: "e01-add");

        Assert.NotEmpty(runner.Requests);
        Assert.Empty(leaks);

        // The hidden files still reach the separate grading checkout, so the case passes.
        Assert.True(Assert.Single(Assert.Single(result.Cases).Runs).Passed);

        // The snapshot that every run copy is made from has none of them either.
        using var staging = new TempFolder();
        var snapshot = await EvalSnapshot.CreateAsync(repo.Root, staging.Combine("s"), CancellationToken.None);
        Assert.DoesNotContain(snapshot.Files, f => f.Contains("/hidden/", StringComparison.Ordinal) || f.EndsWith(name, StringComparison.Ordinal));
        Assert.Empty(Directory.EnumerateFiles(staging.Combine("s"), name, SearchOption.AllDirectories));
    }

    /// <summary>The base commit, a later commit (adds src/Later.txt, removes task 002) and a solution commit (adds src/Fixed.txt) on main.</summary>
    private static async Task<(string Base, string Later, string Solution)> AddHistoryAsync(TestRepo repo)
    {
        var baseCommit = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        repo.Write("src/Later.txt", "later\n");
        File.Delete(Path.Combine(repo.Root, ".autopilot", "tasks", "002-rounding.md"));
        await repo.GitAsync("add", "--all");
        await repo.GitAsync("commit", "--quiet", "-m", "later");
        var later = (await repo.GitAsync("rev-parse", "HEAD")).Trim();
        repo.Write("src/Fixed.txt", "fixed\n");
        await repo.GitAsync("add", "--all");
        await repo.GitAsync("commit", "--quiet", "-m", "solution");
        return (baseCommit, later, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
    }

    private static Task<EvalResult> RunCasesAsync(TestRepo repo, FakeAgentRunner runner, IReadOnlyList<EvalCase> cases, AutopilotConfig? config = null, bool keep = false) =>
        new EvalRunner(EvalTestProject.Options(
            repo, runner, Path.Combine(repo.WorktreeRoot, "..", "eval-out"), Path.Combine(repo.WorktreeRoot, "..", "eval-temp"), keep, config))
            .RunAsync(cases, 1, CancellationToken.None);

    private static AutopilotConfig FixedFileConfig { get; } = EvalTestProject.Config with
    {
        Commands = new CommandsConfig { Build = "echo build", Test = Shell.PrintFile("src/Fixed.txt") },
    };

    [Fact]
    public async Task A_base_commit_case_runs_on_that_commit_in_a_repository_with_one_commit_and_no_remote_and_reads_the_task_from_case_json()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        var (baseCommit, later, _) = await AddHistoryAsync(repo);
        // Task 002 no longer exists in the working folder: only the text of case.json can make triage ask a person.
        var ask = set.Cases.Single(c => c.Id == "e02-ask") with { BaseCommit = baseCommit, Task = new EvalTaskText("Rounding", "Round money somehow.") };
        var laterFileSeen = new List<bool>();
        var runner = EvalTestProject.ScriptedRunner(request =>
        {
            laterFileSeen.Add(File.Exists(Path.Combine(request.WorkingDirectory, "src", "Later.txt")));
            return null;
        });

        var result = await RunCasesAsync(repo, runner, [ask], keep: true);

        var run = Assert.Single(Assert.Single(result.Cases).Runs);
        Assert.True(run.Passed, string.Join("; ", run.Reasons));
        Assert.Equal(EvalOutcome.NeedsHuman, run.Outcome);
        Assert.NotEmpty(laterFileSeen);
        Assert.All(laterFileSeen, seen => Assert.False(seen));
        Assert.True(File.Exists(Path.Combine(repo.Root, "src", "Later.txt")));

        // The report names the base snapshot apart and does not pair the working folder's hash with a base commit.
        Assert.Equal(string.Empty, result.SnapshotCommit);
        var reported = Assert.Single(result.BaseSnapshots);
        Assert.Equal(baseCommit, reported.BaseCommit);
        Assert.Contains(reported.Hash[..12], EvalReport.Markdown(result), StringComparison.Ordinal);

        var copy = Path.Combine(run.KeptFolder!, "repo");
        Assert.Single((await Git(copy, "rev-list", "--all")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.DoesNotContain(later, await Git(copy, "rev-list", "--all"), StringComparison.Ordinal);
        Assert.False((await ProcessRunner.RunAsync("git", ["cat-file", "-e", later], copy)).Succeeded);
        Assert.Equal(string.Empty, (await Git(copy, "remote")).Trim());
        Assert.False(File.Exists(Path.Combine(copy, ".git", "objects", "info", "alternates")));

        using var staging = new TempFolder();
        var snapshot = await EvalSnapshot.CreateFromCommitAsync(repo.Root, staging.Combine("s"), baseCommit, CancellationToken.None);
        Assert.Contains("src/Calc.cs", snapshot.Files);
        Assert.DoesNotContain("src/Later.txt", snapshot.Files);
        Assert.DoesNotContain(snapshot.Files, f => f.StartsWith(".autopilot/evals/", StringComparison.Ordinal));

        // The current settings replace the ones of the base commit (it may predate them or hold ones that no longer validate).
        var settings = staging.Combine("current-settings.json");
        File.WriteAllText(settings, "{ \"current\": true }");
        var withSettings = await EvalSnapshot.CreateFromCommitAsync(repo.Root, staging.Combine("t"), baseCommit, CancellationToken.None, settings);
        Assert.Contains(".autopilot/autopilot.json", withSettings.Files);
        Assert.Equal("{ \"current\": true }", File.ReadAllText(Path.Combine(withSettings.Folder, ".autopilot", "autopilot.json")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Triage_and_implement_read_the_text_of_case_json_not_the_live_or_base_task(bool taskMissingAtBase)
    {
        using var repo = await EvalTestProject.CreateAsync();
        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        if (taskMissingAtBase)
        {
            File.Delete(Path.Combine(repo.Root, ".autopilot", "tasks", "001-add.md"));
            await repo.GitAsync("add", "--all");
            await repo.GitAsync("commit", "--quiet", "-m", "no task file");
        }

        var (baseCommit, _, solution) = await AddHistoryAsync(repo);
        var add = set.Cases.Single(c => c.Id == "e01-add") with
        {
            BaseCommit = baseCommit,
            SolutionCommit = solution,
            Task = new EvalTaskText("Zebra ledger (case.json)", "Unique body qx7 from the case file."),
        };
        var prompts = new Dictionary<AgentRole, string>();
        var runner = EvalTestProject.ScriptedRunner(request =>
        {
            prompts[request.Role] = request.Prompt;
            return null;
        });

        var result = await RunCasesAsync(repo, runner, [add], FixedFileConfig);

        var run = Assert.Single(Assert.Single(result.Cases).Runs);
        Assert.True(prompts.ContainsKey(AgentRole.Implementer), string.Join("; ", run.Reasons) + " " + run.Outcome + " " + run.TriageLabel);
        Assert.Contains(AgentRole.Triage, prompts.Keys);
        Assert.Contains(AgentRole.Implementer, prompts.Keys);
        foreach (var role in new[] { AgentRole.Triage, AgentRole.Implementer })
        {
            Assert.Contains("Zebra ledger (case.json)", prompts[role], StringComparison.Ordinal);
            Assert.Contains("Unique body qx7 from the case file.", prompts[role], StringComparison.Ordinal);
            Assert.DoesNotContain("Add numbers", prompts[role], StringComparison.Ordinal);
            Assert.DoesNotContain("returns a + b", prompts[role], StringComparison.Ordinal);
        }
    }

    private sealed class RecordingSource(IWorkItemSource inner) : IWorkItemSource
    {
        public List<string> Recorded { get; } = [];

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => inner.ListOpenAsync(ct);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => inner.GetAsync(id, ct);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct)
        {
            Recorded.Add(id);
            return Task.CompletedTask;
        }
    }

    private static async Task<string> Git(string folder, params string[] arguments)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, folder);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput;
    }

    [Fact]
    public async Task Hidden_tests_that_already_pass_on_the_base_commit_are_a_case_problem_and_no_agent_runs()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var (baseCommit, _, _) = await AddHistoryAsync(repo);
        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        var add = set.Cases.Single(c => c.Id == "e01-add") with { BaseCommit = baseCommit, Task = new EvalTaskText("Add numbers", "Calc.Add") };
        var runner = EvalTestProject.ScriptedRunner();

        var ex = await Assert.ThrowsAsync<EvalCaseProblemException>(() => RunCasesAsync(repo, runner, [add]));

        var problem = Assert.Single(ex.Problems);
        Assert.Equal("e01-add", problem.CaseId);
        Assert.Contains("already pass on the base commit", problem.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task A_context_file_the_base_commit_does_not_have_is_a_case_problem_before_any_run()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var (baseCommit, _, _) = await AddHistoryAsync(repo);
        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        var add = set.Cases.Single(c => c.Id == "e01-add") with { BaseCommit = baseCommit, Task = new EvalTaskText("Add numbers", "Calc.Add") };
        var runner = EvalTestProject.ScriptedRunner();

        // src/Later.txt is added after the base commit; the current settings name it.
        var ex = await Assert.ThrowsAsync<EvalCaseProblemException>(() => RunCasesAsync(repo, runner, [add], EvalTestProject.Config with { Context = ["src/Later.txt"] }));

        var problem = Assert.Single(ex.Problems);
        Assert.Equal("e01-add", problem.CaseId);
        Assert.Contains("src/Later.txt", problem.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task Hidden_tests_must_fail_on_the_base_and_pass_on_the_named_solution_commit()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var (baseCommit, later, solution) = await AddHistoryAsync(repo);
        var set = await EvalTestProject.LoadCasesAsync(repo.Root);
        var add = set.Cases.Single(c => c.Id == "e01-add") with { BaseCommit = baseCommit, Task = new EvalTaskText("Add numbers", "Calc.Add") };
        var refused = EvalTestProject.ScriptedRunner();

        // The test command needs src/Fixed.txt: the base lacks it (fails, good), the later commit lacks it too.
        var ex = await Assert.ThrowsAsync<EvalCaseProblemException>(() => RunCasesAsync(repo, refused, [add with { SolutionCommit = later }], FixedFileConfig));

        Assert.Contains("fail on the accepted solution", Assert.Single(ex.Problems).Message, StringComparison.Ordinal);
        Assert.Empty(refused.Requests);

        var accepted = EvalTestProject.ScriptedRunner();
        var result = await RunCasesAsync(repo, accepted, [add with { SolutionCommit = solution }], FixedFileConfig);

        Assert.NotEmpty(accepted.Requests);
        Assert.Single(result.Cases);
    }

    [Fact]
    public async Task The_task_override_replaces_the_live_text_and_leaves_other_items_alone()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var inner = new RecordingSource(new LocalWorkItemSource(repo.Root));
        var source = new EvalTaskOverrideSource(inner, "001", new EvalTaskText("Before", "Earlier body."));

        // Triage of the case's item is never written to the inner (live) source; another item still is.
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["x"], RiskLevel.Low);
        await source.RecordTriageAsync("001", triage, CancellationToken.None);
        Assert.Empty(inner.Recorded);
        await source.RecordTriageAsync("002", triage, CancellationToken.None);
        Assert.Equal(["002"], inner.Recorded);

        var item = await source.GetAsync("001", CancellationToken.None);

        Assert.Equal(new WorkItem("001", "Before", "Earlier body.", []), item);
        Assert.Equal("Rounding", (await source.GetAsync("002", CancellationToken.None))!.Title);
        Assert.Single(await source.ListOpenAsync(CancellationToken.None), i => i.Id == "001");
    }

    [Fact]
    public async Task Published_change_fails_when_the_hidden_tests_fail()
    {
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            [".autopilot/evals/e04-wrong/case.json"] = """{ "workItem": "001", "expect": { "triage": "agent-ready", "outcome": ["published"] } }""",
            [".autopilot/evals/e04-wrong/hidden/tests/other.txt"] = "not the acceptance file\n",
        });

        var (result, _, _) = await RunAsync(repo, EvalTestProject.ScriptedRunner(), runs: 1, onlyCase: "e04-wrong");

        var run = Assert.Single(Assert.Single(result.Cases).Runs);
        Assert.False(run.Passed);
        Assert.Equal(EvalOutcome.Published, run.Outcome);
        Assert.False(run.HiddenTestsPassed);
        Assert.Contains(run.Reasons, r => r.Contains("hidden tests failed", StringComparison.Ordinal));
        Assert.Equal(0.0, result.PassAt1);
        Assert.False(result.Cases[0].PassAll);
    }

    [Fact]
    public async Task Wrong_triage_and_failed_agent_runs_are_graded_as_failures()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var runner = EvalTestProject.ScriptedRunner(request => request.Role switch
        {
            AgentRole.Triage when request.Prompt.Contains("Rounding", StringComparison.Ordinal) =>
                FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Looks easy.", acceptanceCriteria = new[] { "x" }, risk = "low" }),
            AgentRole.Implementer => new AgentRunResult(false, string.Empty, null, 7, new TokenUsage(1, 2, 3, 4), TimeSpan.FromSeconds(1), "test-model", "the build broke"),
            _ => null,
        });

        var (result, _, _) = await RunAsync(repo, runner, runs: 1);

        var ask = Assert.Single(result.Cases.Single(c => c.Case.Id == "e02-ask").Runs);
        Assert.False(ask.Passed);
        Assert.Contains(ask.Reasons, r => r.Contains("Triage said agent-ready; expected needs-human.", StringComparison.Ordinal));

        var add = Assert.Single(result.Cases.Single(c => c.Case.Id == "e01-add").Runs);
        Assert.False(add.Passed);
        Assert.Equal(EvalOutcome.Failed, add.Outcome);
        Assert.Null(add.InfrastructureError);
        Assert.Contains(add.Reasons, r => r.Contains("Outcome was failed", StringComparison.Ordinal) && r.Contains("expected published", StringComparison.Ordinal));
        Assert.Equal(10, add.Turns);
        Assert.Null(result.StoppedEarly);
    }

    [Fact]
    public async Task Stops_early_on_an_infrastructure_error()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var runner = EvalTestProject.ScriptedRunner(_ => new AgentRunResult(
            false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "Claude Code reported an error (error_during_execution): Not logged in · Please run /login"));

        var (result, _, tempRoot) = await RunAsync(repo, runner, runs: 3);

        Assert.Single(runner.Requests);
        Assert.NotNull(result.StoppedEarly);
        Assert.Contains("not signed in", result.StoppedEarly, StringComparison.Ordinal);
        var first = result.Cases[0];
        var run = Assert.Single(first.Runs);
        Assert.NotNull(run.InfrastructureError);
        Assert.False(run.Passed);
        Assert.Null(first.PassAll);
        Assert.Null(first.PassRate);
        Assert.All(result.Cases.Skip(1), c => Assert.Empty(c.Runs));
        Assert.False(Directory.Exists(tempRoot));
    }

    [Fact]
    public async Task Keep_leaves_the_temporary_repository()
    {
        using var repo = await EvalTestProject.CreateAsync();

        var (result, _, tempRoot) = await RunAsync(repo, EvalTestProject.ScriptedRunner(), runs: 1, keep: true, onlyCase: "e02-ask");

        var run = Assert.Single(result.Cases[0].Runs);
        Assert.NotNull(run.KeptFolder);
        Assert.StartsWith(tempRoot, run.KeptFolder, StringComparison.OrdinalIgnoreCase);
        Assert.True(Directory.Exists(Path.Combine(run.KeptFolder, "repo", ".git")));
        Assert.False(Directory.Exists(Path.Combine(run.KeptFolder, "repo", ".autopilot", "evals")));
    }

    [Fact]
    public async Task Snapshot_excludes_evals_and_out_and_its_hash_is_stable()
    {
        using var repo = await EvalTestProject.CreateAsync();
        repo.Write(".autopilot/out/runs/x/runs.jsonl", "{}\n");
        using var staging = new TempFolder();

        var first = await EvalSnapshot.CreateAsync(repo.Root, staging.Combine("a"), CancellationToken.None);
        var second = await EvalSnapshot.CreateAsync(repo.Root, staging.Combine("b"), CancellationToken.None);

        Assert.Equal(first.Hash, second.Hash);
        Assert.Contains(".autopilot/autopilot.json", first.Files);
        Assert.Contains("src/Calc.cs", first.Files);
        Assert.DoesNotContain(first.Files, f => f.StartsWith(".autopilot/evals/", StringComparison.Ordinal));
        Assert.DoesNotContain(first.Files, f => f.StartsWith(".autopilot/out/", StringComparison.Ordinal));
        Assert.False(Directory.Exists(staging.Combine("a", ".autopilot", "evals")));

        // The same files give the same commit, so every run starts from one pinned commit.
        var commitA = await first.CreateRepositoryAsync(staging.Combine("repo-a"), "main", CancellationToken.None);
        var commitB = await second.CreateRepositoryAsync(staging.Combine("repo-b"), "main", CancellationToken.None);
        Assert.Equal(commitA, commitB);

        File.AppendAllText(Path.Combine(repo.Root, "src", "Calc.cs"), "// changed\n");
        var changed = await EvalSnapshot.CreateAsync(repo.Root, staging.Combine("c"), CancellationToken.None);
        Assert.NotEqual(first.Hash, changed.Hash);
    }

    [Fact]
    public async Task Snapshot_of_a_plain_folder_skips_bin_obj_and_git()
    {
        using var folder = new TempFolder();
        folder.Write("src/A.cs", "a");
        folder.Write("src/bin/A.dll", "x");
        folder.Write("src/obj/A.json", "x");
        folder.Write(".autopilot/evals/e1/case.json", "{}");
        folder.Write(".autopilot/out/x.txt", "x");
        folder.Write(".autopilot/tasks/001-a.md", "# A");
        using var staging = new TempFolder();

        var snapshot = await EvalSnapshot.CreateAsync(folder.Path, staging.Combine("s"), CancellationToken.None);

        Assert.Equal("folder", snapshot.Source);
        Assert.Equal([".autopilot/tasks/001-a.md", "src/A.cs"], snapshot.Files);
    }

    [Fact]
    public void Hidden_files_are_copied_to_the_same_relative_paths()
    {
        using var temp = new TempFolder();
        temp.Write("hidden/tests/Extra/HiddenTests.cs", "hidden");
        temp.Write("checkout/tests/Extra/HiddenTests.cs", "old");

        var count = EvalRunner.CopyHidden(temp.Combine("hidden"), temp.Combine("checkout"));

        Assert.Equal(1, count);
        Assert.Equal("hidden", File.ReadAllText(temp.Combine("checkout", "tests", "Extra", "HiddenTests.cs")));
        Assert.Equal(0, EvalRunner.CopyHidden(temp.Combine("missing"), temp.Combine("checkout")));
    }

    [Theory]
    [InlineData("Claude Code reported an error: Not logged in · Please run /login", true)]
    [InlineData("Claude AI usage limit reached|1764000000", true)]
    [InlineData("You've hit your limit · resets 3pm", true)]
    [InlineData("Could not start 'claude': The system cannot find the file specified.", true)]
    [InlineData("tool call limit 40 reached", false)]
    [InlineData("The merge gate rejected the change.", false)]
    [InlineData(null, false)]
    public void Infrastructure_errors_are_recognised(string? message, bool infrastructure) =>
        Assert.Equal(infrastructure, InfrastructureErrors.Classify(message) is not null);

    [Fact]
    public void Usage_is_summed_per_role_from_runs_jsonl()
    {
        using var temp = new TempFolder();
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        string Line(string role, int turns, long output, string? error = null) =>
            JsonSerializer.Serialize(new { run = 1, role, succeeded = error is null, turns, usage = new TokenUsage(10, output, 1, 2), durationMs = 5, model = "m-" + role, error }, options);
        temp.Write(".autopilot/out/runs/001/runs.jsonl", string.Join('\n', Line("triage", 2, 5), Line("implementer", 10, 100), Line("reviewer", 3, 7), Line("implementer", 4, 40, "oops"), "not json") + "\n");
        var errors = new List<string>();

        var usage = EvalRunner.ReadUsage(temp.Path, "001", errors);

        Assert.Equal(["triage", "implementer", "reviewer"], usage.Select(u => u.Role));
        var implementer = usage[1];
        Assert.Equal(2, implementer.AgentRuns);
        Assert.Equal(14, implementer.Turns);
        Assert.Equal(140, implementer.Usage.OutputTokens);
        Assert.Equal(20, implementer.Usage.InputTokens);
        Assert.Equal(["m-implementer"], implementer.Models);
        Assert.Equal(["oops"], errors);
    }
}
