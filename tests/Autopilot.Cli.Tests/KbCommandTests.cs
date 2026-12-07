using Autopilot.Core.Knowledge;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

public sealed class KbCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
        foreach (var repo in _repos)
        {
            repo.Dispose();
        }
    }

    private readonly List<TestRepo> _repos = [];

    private static string Head(string repo) =>
        File.ReadAllText(Path.Combine(repo, ".git", "refs", "heads", "main")).Trim();

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Search_builds_the_index_when_missing_and_index_prints_counts()
    {
        var repo = _temp.Combine("repo");
        Directory.CreateDirectory(Path.Combine(repo, "docs", "knowledge"));
        File.WriteAllText(Path.Combine(repo, "docs", "knowledge", "a.md"), "---\nkind: rule\ntags: [x]\n---\n# Caching\nwidgets are cached");

        var search = await RunAsync("kb", "search", "widgets", "--project", repo);
        Assert.Equal(0, search.Exit);
        Assert.Contains("docs/knowledge/a.md", search.Out);
        Assert.Contains("[widgets]", search.Out);

        Assert.Contains("No matches", (await RunAsync("kb", "search", "widgets", "--kind", "note", "--project", repo)).Out);
        Assert.Contains("docs/knowledge/a.md", (await RunAsync("kb", "search", "widgets", "--tag", "x", "--limit", "1", "--project", repo)).Out);

        var index = await RunAsync("kb", "index", "--project", repo);
        Assert.Equal(0, index.Exit);
        Assert.Contains("Indexed 1, skipped 0, removed 0", index.Out);
    }

    private async Task<(string Repo, KbProposalStore Store)> RegisteredAsync()
    {
        var testRepo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["docs/knowledge/keep.md"] = "---\ntitle: Keep\n---\nkeep\n" });
        _repos.Add(testRepo);
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", testRepo.Root)).Exit);
        return (testRepo.Root, new KbProposalStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo"));
    }

    [Fact]
    public async Task Proposals_list_says_so_when_empty_and_prints_pending_ones()
    {
        var (_, store) = await RegisteredAsync();
        var empty = await RunAsync("kb", "proposals", "list", "--project", "demo");
        Assert.Equal(0, empty.Exit);
        Assert.Contains("No pending", empty.Out);

        var id = store.Add(new KbProposal(KbProposalKind.MarkStale, "docs/knowledge/a.md", "", ["5"]))!.Id;
        var done = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/b.md", "# B", ["5"]))!.Id;
        store.Reject(done);

        var list = await RunAsync("kb", "proposals", "list", "--project", "demo");
        Assert.Equal(0, list.Exit);
        Assert.Contains($"{id}  MarkStale  docs/knowledge/a.md  pending", list.Out);
        Assert.DoesNotContain("b.md", list.Out);
    }

    [Fact]
    public async Task Keeper_stats_prints_a_row_per_version_with_the_acceptance_rate()
    {
        var (_, store) = await RegisteredAsync();
        Assert.Contains("No knowledge base proposals", (await RunAsync("kb", "keeper-stats", "--project", "demo")).Out);

        KbProposal Make(string name, string version) =>
            store.Add(new KbProposal(KbProposalKind.NewEntry, $"docs/knowledge/{name}.md", "# " + name, ["5"]) { KeeperPromptVersion = version })!;
        store.Accept(Make("a1", "aaaaaaaaaaaa").Id);
        store.Accept(Make("a2", "aaaaaaaaaaaa").Id);
        store.Reject(Make("a3", "aaaaaaaaaaaa").Id);
        Make("a4", "aaaaaaaaaaaa");
        Make("b1", "bbbbbbbbbbbb");
        var empty = Make("p1", "");

        var result = await RunAsync("kb", "keeper-stats", "--project", "demo");
        Assert.Equal(0, result.Exit);
        var lines = result.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(["aaaaaaaaaaaa", "2", "1", "1", "0.67"], lines.Single(l => l.StartsWith("aaaaaaaaaaaa", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(["bbbbbbbbbbbb", "0", "0", "1", "-"], lines.Single(l => l.StartsWith("bbbbbbbbbbbb", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(["(none)", "0", "0", "1", "-"], lines.Single(l => l.StartsWith("(none)", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.NotNull(empty);
    }

    [Fact]
    public async Task Proposals_accept_writes_files_without_committing_and_reject_keeps_a_record()
    {
        var (repo, store) = await RegisteredAsync();
        var head = Head(repo);
        var newId = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/n.md", "---\ntitle: N\n---\ntext", ["12"]))!.Id;
        File.WriteAllText(Path.Combine(repo, "docs", "knowledge", "c.md"), "---\ntitle: C\n---\none\n");
        var changeId = store.Add(new KbProposal(KbProposalKind.ChangeEntry, "docs/knowledge/c.md", "@@ -1 +1 @@\n-one\n+two\n", ["12"]))!.Id;
        var rejected = new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/r.md", "# R", ["12"]);
        var rejectId = store.Add(rejected)!.Id;

        var dayBefore = DateTime.Now;
        var accept = await RunAsync("kb", "proposals", "accept", newId.ToString(), "--project", "demo");
        var dayAfter = DateTime.Now;
        Assert.Equal(0, accept.Exit);
        var text = File.ReadAllText(Path.Combine(repo, "docs", "knowledge", "n.md"));
        // Either day, when the accept ran over midnight.
        Assert.True(text.Contains($"updated: {dayBefore:yyyy-MM-dd}", StringComparison.Ordinal) || text.Contains($"updated: {dayAfter:yyyy-MM-dd}", StringComparison.Ordinal), text);
        Assert.Contains("sources: [12]", text);
        Assert.Equal(0, (await RunAsync("kb", "proposals", "accept", changeId.ToString(), "--project", "demo")).Exit);
        Assert.Contains("two", File.ReadAllText(Path.Combine(repo, "docs", "knowledge", "c.md")));
        Assert.Equal(head, Head(repo));

        Assert.Equal(0, (await RunAsync("kb", "proposals", "reject", rejectId.ToString(), "--project", "demo")).Exit);
        Assert.False(File.Exists(Path.Combine(repo, "docs", "knowledge", "r.md")));
        Assert.Equal(KbProposalStatus.Rejected, store.Get(rejectId)!.Status);
        Assert.Null(store.Add(rejected));
    }

    [Fact]
    public async Task Proposals_errors_exit_non_zero_and_change_no_file()
    {
        var (repo, store) = await RegisteredAsync();
        var original = "---\ntitle: C\n---\none\n";
        var file = Path.Combine(repo, "docs", "knowledge", "c.md");
        File.WriteAllText(file, original);
        var bad = store.Add(new KbProposal(KbProposalKind.ChangeEntry, "docs/knowledge/c.md", "@@ -1 +1 @@\n-nope\n+two\n", ["1"]))!.Id;
        var escape = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/../../x.md", "# X", ["1"]))!.Id;
        var protectedPath = store.Add(new KbProposal(KbProposalKind.NewEntry, ".autopilot/x.md", "# X", ["1"]))!.Id;
        var decided = store.Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/d.md", "# D", ["1"]))!.Id;
        store.Reject(decided);

        foreach (var id in new[] { bad, escape, protectedPath, decided, 999 })
        {
            var accept = await RunAsync("kb", "proposals", "accept", id.ToString(), "--project", "demo");
            Assert.NotEqual(0, accept.Exit);
            Assert.NotEmpty(accept.Err);
        }

        var reject = await RunAsync("kb", "proposals", "reject", "999", "--project", "demo");
        Assert.NotEqual(0, reject.Exit);
        Assert.NotEqual(0, (await RunAsync("kb", "proposals", "reject", decided.ToString(), "--project", "demo")).Exit);
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Equal(KbProposalStatus.Pending, store.Get(bad)!.Status);
        Assert.False(File.Exists(Path.Combine(repo, "docs", "knowledge", "d.md")));
        Assert.False(Directory.Exists(Path.Combine(repo, ".autopilot")));
    }
}
