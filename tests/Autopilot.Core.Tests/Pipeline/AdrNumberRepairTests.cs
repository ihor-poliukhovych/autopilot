using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Tests.Docs;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>
/// Two branches that each add an ADR under the same number merge into one tree with two records of that number
/// (ADR 0053). The repair step gives the task's record the next free number, in its file name, its heading, the
/// index and the task's own links, and commits that. It runs on real git repositories.
/// </summary>
public sealed class AdrNumberRepairTests : IDisposable
{
    private const string Adr = "docs/adr";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-tests", "adrnum-" + Guid.NewGuid().ToString("N")[..8]);

    public AdrNumberRepairTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    [Fact]
    public async Task Task_adr_with_a_number_the_base_took_meanwhile_moves_to_the_next_free_number()
    {
        // The case of task 762: the task adds 0047-x, the integration branch adds a different 0047-y.
        var repo = await CreateAsync();
        await BranchAsync(repo, "integration", () => AddAdr(repo, 47, "y", "Decision y"));
        await BranchAsync(repo, "task", () =>
        {
            AddAdr(repo, 47, "x", "Decision x");
            Append(repo, "DECISIONS.md", "\n## D-002 Decision x (accepted)\n\nSee ADR 0047, [the record](docs/adr/0047-x.md).\n");
            Write(repo, "docs/knowledge/page.md", "# Page\n\nHow x works (ADR 0047), see [the record](../adr/0047-x.md).\n");
        });
        var git = new GitClient(repo);
        var (head, _) = await git.StartMergeAsync(repo, "integration", "Merge integration into task");
        Assert.NotNull(head);

        var moved = await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^1", "HEAD^2");

        var one = Assert.Single(moved);
        Assert.Equal(("docs/adr/0047-x.md", "docs/adr/0048-x.md"), (one.From, one.To));
        Assert.Equal(["0046-old.md", "0047-y.md", "0048-x.md"], AdrFiles(repo));
        Assert.StartsWith("# 0048. Decision x", Read(repo, "docs/adr/0048-x.md"), StringComparison.Ordinal);
        Assert.StartsWith("# 0047. Decision y", Read(repo, "docs/adr/0047-y.md"), StringComparison.Ordinal);

        var index = Read(repo, "docs/adr/README.md");
        Assert.Contains("| [0047](0047-y.md) | Decision y |", index, StringComparison.Ordinal);
        Assert.Contains("| [0048](0048-x.md) | Decision x |", index, StringComparison.Ordinal);
        Assert.DoesNotContain("0047-x.md", index, StringComparison.Ordinal);
        Assert.Empty(AdrStructureTests.Validate(Path.Combine(repo, "docs", "adr")));

        // The task's own links follow the record; what the other branch wrote about its 0047 stays.
        Assert.Equal("# Page\n\nHow x works (ADR 0048), see [the record](../adr/0048-x.md).\n", Read(repo, "docs/knowledge/page.md"));
        var decisions = Read(repo, "DECISIONS.md");
        Assert.Contains("See ADR 0048, [the record](docs/adr/0048-x.md).", decisions, StringComparison.Ordinal);
        Assert.Contains("Decision y is ADR 0047.", decisions, StringComparison.Ordinal);

        // One commit on top of the merge, and nothing left uncommitted.
        Assert.Equal(string.Empty, await GitAsync(repo, "status", "--porcelain"));
        Assert.Equal(head, await GitAsync(repo, "rev-parse", "HEAD^"));
        Assert.Equal("docs(adr): renumber 0047 to 0048", await GitAsync(repo, "log", "-1", "--format=%s"));
    }

    [Fact]
    public async Task Two_adrs_of_the_task_get_two_free_numbers()
    {
        var repo = await CreateAsync();
        await BranchAsync(repo, "integration", () =>
        {
            AddAdr(repo, 47, "y", "Decision y");
            AddAdr(repo, 48, "z", "Decision z");
        });
        await BranchAsync(repo, "task", () =>
        {
            AddAdr(repo, 47, "a", "Decision a");
            AddAdr(repo, 48, "b", "Decision b");
        });
        var git = new GitClient(repo);
        Assert.NotNull((await git.StartMergeAsync(repo, "integration", "Merge integration into task")).Head);

        var moved = await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^1", "HEAD^2");

        Assert.Equal([("docs/adr/0047-a.md", "docs/adr/0049-a.md"), ("docs/adr/0048-b.md", "docs/adr/0050-b.md")], moved.Select(m => (m.From, m.To)));
        Assert.Equal(["0046-old.md", "0047-y.md", "0048-z.md", "0049-a.md", "0050-b.md"], AdrFiles(repo));
        Assert.StartsWith("# 0049. Decision a", Read(repo, "docs/adr/0049-a.md"), StringComparison.Ordinal);
        Assert.StartsWith("# 0050. Decision b", Read(repo, "docs/adr/0050-b.md"), StringComparison.Ordinal);
        var index = Read(repo, "docs/adr/README.md");
        Assert.Contains("| [0049](0049-a.md) | Decision a |", index, StringComparison.Ordinal);
        Assert.Contains("| [0050](0050-b.md) | Decision b |", index, StringComparison.Ordinal);
        Assert.Empty(AdrStructureTests.Validate(Path.Combine(repo, "docs", "adr")));
        Assert.Equal("docs(adr): renumber 0047 to 0049, 0048 to 0050", await GitAsync(repo, "log", "-1", "--format=%s"));
    }

    [Fact]
    public async Task Only_the_colliding_adr_of_the_task_moves()
    {
        var repo = await CreateAsync();
        await BranchAsync(repo, "integration", () => AddAdr(repo, 47, "y", "Decision y"));
        await BranchAsync(repo, "task", () =>
        {
            AddAdr(repo, 47, "a", "Decision a");
            AddAdr(repo, 48, "b", "Decision b");
        });
        var git = new GitClient(repo);
        Assert.NotNull((await git.StartMergeAsync(repo, "integration", "Merge integration into task")).Head);

        await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^1", "HEAD^2");

        Assert.Equal(["0046-old.md", "0047-y.md", "0048-b.md", "0049-a.md"], AdrFiles(repo));
        Assert.Empty(AdrStructureTests.Validate(Path.Combine(repo, "docs", "adr")));
    }

    [Fact]
    public async Task Nothing_to_renumber_changes_nothing_and_makes_no_commit()
    {
        var repo = await CreateAsync();
        await BranchAsync(repo, "integration", () => AddAdr(repo, 47, "y", "Decision y"));
        await BranchAsync(repo, "task", () => AddAdr(repo, 48, "x", "Decision x"));
        var git = new GitClient(repo);
        var (head, _) = await git.StartMergeAsync(repo, "integration", "Merge integration into task");
        Assert.NotNull(head);

        var moved = await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^1", "HEAD^2");

        Assert.Empty(moved);
        Assert.Equal(head, await GitAsync(repo, "rev-parse", "HEAD"));
        Assert.Equal(string.Empty, await GitAsync(repo, "status", "--porcelain"));
    }

    [Fact]
    public async Task Task_merged_into_the_integration_branch_is_renumbered_there_and_the_other_record_is_left_alone()
    {
        var repo = await CreateAsync();
        await BranchAsync(repo, "integration", () => AddAdr(repo, 47, "y", "Decision y"));
        await BranchAsync(repo, "task", () => AddAdr(repo, 47, "x", "Decision x"));
        await GitAsync(repo, "checkout", "-q", "--detach", "integration");
        var before = Read(repo, "docs/adr/0047-y.md");
        var git = new GitClient(repo);
        Assert.NotNull((await git.StartMergeAsync(repo, "task", "chore: merge task 1")).Head);

        // Here the task is the second parent of the merge.
        var moved = await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^2", "HEAD^1");

        Assert.Single(moved);
        Assert.Equal(["0046-old.md", "0047-y.md", "0048-x.md"], AdrFiles(repo));
        Assert.Equal(before, Read(repo, "docs/adr/0047-y.md"));
        Assert.Empty(AdrStructureTests.Validate(Path.Combine(repo, "docs", "adr")));
    }

    [Fact]
    public async Task Mention_of_a_record_that_had_the_number_before_the_task_is_not_rewritten()
    {
        // The task took a number that was never free: its record moves, but "ADR 0046" in its text may mean the old record.
        var repo = await CreateAsync();
        await BranchAsync(repo, "integration", () => AddAdr(repo, 47, "y", "Decision y"));
        await BranchAsync(repo, "task", () =>
        {
            AddAdr(repo, 46, "x", "Decision x");
            Write(repo, "docs/knowledge/page.md", "# Page\n\nBuilds on ADR 0046, see [the new record](../adr/0046-x.md).\n");
        });
        var git = new GitClient(repo);
        Assert.NotNull((await git.StartMergeAsync(repo, "integration", "Merge integration into task")).Head);

        await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^1", "HEAD^2");

        Assert.Equal(["0046-old.md", "0047-y.md", "0048-x.md"], AdrFiles(repo));
        Assert.Equal("# Page\n\nBuilds on ADR 0046, see [the new record](../adr/0048-x.md).\n", Read(repo, "docs/knowledge/page.md"));
        Assert.Empty(AdrStructureTests.Validate(Path.Combine(repo, "docs", "adr")));
    }

    [Fact]
    public async Task Two_records_of_one_number_that_the_task_did_not_add_are_left_alone()
    {
        var repo = await CreateAsync();
        await BranchAsync(repo, "integration", () =>
        {
            AddAdr(repo, 47, "y", "Decision y");
            AddAdr(repo, 47, "z", "Decision z");
        });
        await BranchAsync(repo, "task", () => Write(repo, "src.txt", "code\n"));
        var git = new GitClient(repo);
        var (head, _) = await git.StartMergeAsync(repo, "integration", "Merge integration into task");

        var moved = await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^1", "HEAD^2");

        Assert.Empty(moved);
        Assert.Equal(head, await GitAsync(repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Project_without_an_adr_folder_is_left_alone()
    {
        var repo = Path.Combine(_root, "plain");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        Write(repo, "a.txt", "a\n");
        await CommitAsync(repo, "start");
        await BranchAsync(repo, "integration", () => Write(repo, "b.txt", "b\n"));
        await BranchAsync(repo, "task", () => Write(repo, "c.txt", "c\n"));
        var git = new GitClient(repo);
        var (head, _) = await git.StartMergeAsync(repo, "integration", "Merge integration into task");

        Assert.Empty(await AdrNumberRepair.RunAsync(git, repo, Adr, "HEAD^1", "HEAD^2"));
        Assert.Equal(head, await GitAsync(repo, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Pool_merge_of_a_second_task_with_the_same_number_renumbers_it_before_the_check_of_the_merge()
    {
        var repo = await CreateAsync();
        await BranchAsync(repo, "task-a", () => AddAdr(repo, 47, "a", "Decision a"));
        await BranchAsync(repo, "task-b", () => AddAdr(repo, 47, "b", "Decision b"));
        await GitAsync(repo, "checkout", "-q", "main");
        var config = new AutopilotConfig { Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true, Branch = "integration/x", Verify = IntegrationVerifyModes.Always } } };
        var checkedFolders = new List<List<string>>();
        var integration = new IntegrationService(new Autopilot.Core.Workspace.Workspace(Path.Combine(_root, "ws")), "demo", new GitClient(repo), config, Path.Combine(_root, "wt"),
            (worktree, _) =>
            {
                // What the project's own tests would see in the merged tree.
                checkedFolders.Add(AdrStructureTests.Validate(Path.Combine(worktree, "docs", "adr")));
                return Task.FromResult((true, string.Empty));
            });
        await integration.EnsureBranchAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        Assert.True((await integration.MergeAsync("1", "task-a", CancellationToken.None)).Merged);
        var second = await integration.MergeAsync("2", "task-b", CancellationToken.None);

        Assert.True(second.Merged, second.Message);
        Assert.Equal(2, checkedFolders.Count);
        Assert.All(checkedFolders, Assert.Empty);
        var files = (await GitAsync(repo, "ls-tree", "--name-only", "integration/x", "--", "docs/adr/")).Split('\n', StringSplitOptions.TrimEntries);
        Assert.Contains("docs/adr/0047-a.md", files);
        Assert.Contains("docs/adr/0048-b.md", files);
        Assert.DoesNotContain("docs/adr/0047-b.md", files);
        Assert.Contains("| [0048](0048-b.md) | Decision b |", await GitAsync(repo, "show", "integration/x:docs/adr/README.md"), StringComparison.Ordinal);
        Assert.Equal(await GitAsync(repo, "rev-parse", "integration/x"), integration.Info().Merges[^1].Commit);
    }

    [Fact]
    public async Task Publish_check_renumbers_a_record_whose_number_main_took_after_the_branch_started()
    {
        // The branch never merged main: main got a 0047 after the task started, and the draft is about to be published.
        var repo = await CreateAsync();
        await BranchAsync(repo, "task", () =>
        {
            AddAdr(repo, 47, "x", "Decision x");
            Write(repo, "docs/knowledge/page.md", "# Page\n\nHow x works (ADR 0047), see [the record](../adr/0047-x.md).\n");
        });
        await GitAsync(repo, "checkout", "-q", "main");
        AddAdr(repo, 47, "y", "Decision y");
        await CommitAsync(repo, "main moved");
        await GitAsync(repo, "checkout", "-q", "task");
        var git = new GitClient(repo);

        var (moved, held, _) = await AdrNumberRepair.EnsureFreeAsync(git, repo, Adr, "main", new HashSet<string>());

        var one = Assert.Single(moved);
        Assert.Equal(("docs/adr/0047-x.md", "docs/adr/0048-x.md"), (one.From, one.To));
        Assert.Equal(["0048"], held);
        Assert.Equal(["0046-old.md", "0048-x.md"], AdrFiles(repo));
        Assert.StartsWith("# 0048. Decision x", Read(repo, "docs/adr/0048-x.md"), StringComparison.Ordinal);
        Assert.Contains("| [0048](0048-x.md) | Decision x |", Read(repo, "docs/adr/README.md"), StringComparison.Ordinal);
        Assert.DoesNotContain("0047", Read(repo, "docs/adr/README.md"), StringComparison.Ordinal);
        Assert.Equal("# Page\n\nHow x works (ADR 0048), see [the record](../adr/0048-x.md).\n", Read(repo, "docs/knowledge/page.md"));
        Assert.Equal(string.Empty, await GitAsync(repo, "status", "--porcelain"));
        Assert.Equal("docs(adr): renumber 0047 to 0048", await GitAsync(repo, "log", "-1", "--format=%s"));
    }

    [Fact]
    public async Task Publish_check_renumbers_a_number_held_by_another_draft_of_the_run_and_leaves_a_free_one_alone()
    {
        var repo = await CreateAsync();
        await BranchAsync(repo, "task", () => AddAdr(repo, 47, "x", "Decision x"));
        var git = new GitClient(repo);

        var free = await AdrNumberRepair.EnsureFreeAsync(git, repo, Adr, "main", new HashSet<string>());
        Assert.Empty(free.Moved);
        Assert.Equal(["0047"], free.Held);
        Assert.Equal("task", await GitAsync(repo, "log", "-1", "--format=%s"));

        var clash = await AdrNumberRepair.EnsureFreeAsync(git, repo, Adr, "main", new HashSet<string> { "0047", "0048" });
        Assert.Equal("docs/adr/0049-x.md", Assert.Single(clash.Moved).To);
        Assert.Equal(["0049"], clash.Held);

        // The reservations of the run: a draft sees the numbers of the others, never its own.
        AdrNumberReservations.Hold(repo, "1", ["0047"]);
        AdrNumberReservations.Hold(repo, "2", ["0048"]);
        Assert.Equal(["0047"], AdrNumberReservations.HeldByOthers(repo, "2"));
        Assert.Equal(["0048"], AdrNumberReservations.HeldByOthers(repo, "1"));
    }

    [Fact]
    public async Task Publish_check_skips_a_project_without_an_adr_folder_and_a_branch_that_added_no_record()
    {
        var plain = Path.Combine(_root, "plain2");
        Directory.CreateDirectory(plain);
        await GitAsync(plain, "init", "-q", "-b", "main");
        Write(plain, "a.txt", "a\n");
        await CommitAsync(plain, "start");
        Assert.Empty((await AdrNumberRepair.EnsureFreeAsync(new GitClient(plain), plain, Adr, "main", new HashSet<string>())).Moved);

        var repo = await CreateAsync();
        await BranchAsync(repo, "task", () => Write(repo, "c.txt", "c\n"));
        var none = await AdrNumberRepair.EnsureFreeAsync(new GitClient(repo), repo, Adr, "main", new HashSet<string> { "0047" });
        Assert.Empty(none.Moved);
        Assert.Empty(none.Held);
    }

    // A repository on main with one record (0046), the index, DECISIONS.md and a knowledge page. The index and
    // DECISIONS.md merge as a union, as in this repository, so two branches that append to them do not conflict.
    private async Task<string> CreateAsync()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "config", "core.autocrlf", "false");
        Write(repo, ".gitattributes", "docs/adr/README.md merge=union\nDECISIONS.md merge=union\n");
        Write(repo, "docs/adr/template.md", "# NNNN. Title\n");
        Write(repo, "docs/adr/README.md", "# ADRs\n\n## Index\n\n| Number | Title | Status | Date |\n|--------|-------|--------|------|\n");
        Write(repo, "DECISIONS.md", "# Decisions\n");
        Write(repo, "docs/knowledge/page.md", "# Page\n");
        AddAdr(repo, 46, "old", "Decision old");
        await CommitAsync(repo, "start");
        return repo;
    }

    // Makes a branch from main with the changes of <paramref name="change"/> as one commit, and stays on it.
    private static async Task BranchAsync(string repo, string branch, Action change)
    {
        await GitAsync(repo, "checkout", "-q", "-b", branch, "main");
        change();
        await CommitAsync(repo, branch);
    }

    private static void AddAdr(string repo, int number, string slug, string title)
    {
        var body = string.Concat(new[] { "Status", "Date", "Context", "Decision", "Consequences", "Alternatives considered" }.Select(h => $"## {h}\n\ntext\n\n"));
        Write(repo, $"docs/adr/{number:D4}-{slug}.md", $"# {number:D4}. {title}\n\n{body}");
        Append(repo, "docs/adr/README.md", $"| [{number:D4}]({number:D4}-{slug}.md) | {title} | accepted | 2026-12-06 |\n");
        Append(repo, "DECISIONS.md", $"\n{title} is ADR {number:D4}.\n");
    }

    private static List<string> AdrFiles(string repo) =>
        Directory.GetFiles(Path.Combine(repo, "docs", "adr"), "0*.md").Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToList();

    private static string Read(string repo, string path) => File.ReadAllText(Path.Combine(repo, path));

    private static void Write(string repo, string path, string text)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static void Append(string repo, string path, string text) => File.AppendAllText(Path.Combine(repo, path), text);

    private static async Task<string> GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    private static async Task CommitAsync(string dir, string message)
    {
        await GitAsync(dir, "add", "--all");
        await GitAsync(dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
    }
}
