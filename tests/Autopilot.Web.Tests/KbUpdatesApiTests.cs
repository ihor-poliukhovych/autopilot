using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web.Tests;

/// <summary>
/// ADR 0030: saving a knowledge entry, accepting a proposal and editing a decision record commit to the branch for the
/// knowledge base and open or update ONE draft pull request. The tests use a temp git repository with a bare remote and a
/// fake publisher; they never touch the live workspace or a real remote.
/// </summary>
public sealed class KbUpdatesApiTests
{
    private const string Entry = "/api/projects/demo/kb/entry";
    private const string Branch = "autopilot/kb/updates";
    private const string Path1 = "docs/knowledge/rules/a.md";

    internal sealed class FakePullRequests : IKbPullRequests
    {
        public List<KbPullRequestRequest> Requests { get; } = [];

        public Exception? Failure { get; set; }

        public Task<KbPullRequest> EnsureDraftAsync(KbPullRequestRequest request, CancellationToken ct)
        {
            if (Failure is not null) throw Failure;
            Requests.Add(request);
            // The open pull request of the branch is updated; once it was merged or closed, a new one is opened, as the real publishers do.
            if (Numbers.LastOrDefault(n => !Closed.Contains(n)) is var open and > 0)
            {
                return Task.FromResult(new KbPullRequest(open, $"https://example.test/pr/{open}", false));
            }

            var number = Numbers.Count == 0 ? 42 : Numbers.Max() + 1;
            Numbers.Add(number);
            return Task.FromResult(new KbPullRequest(number, $"https://example.test/pr/{number}", true));
        }

        public List<int> Numbers { get; } = [];

        /// <summary>Pull requests a person merged or closed.</summary>
        public HashSet<int> Closed { get; } = [];

        public List<int> StateQueries { get; } = [];

        public Task<bool> IsOpenAsync(int number, CancellationToken ct)
        {
            StateQueries.Add(number);
            return Task.FromResult(!Closed.Contains(number));
        }
    }

    internal sealed record Repo(string Folder, string Remote);

    // Git writes its object files read-only, which a plain recursive delete cannot remove on Windows.
    internal sealed class GitCleanup(UiFixture ui) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            var root = Path.GetDirectoryName(ui.RepoFolder)!;
            if (Directory.Exists(root))
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }
            }

            await ui.DisposeAsync();
        }
    }

    internal static string Git(string folder, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Autopilot.Core.Process.GitExecutable.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }

    // Replaces the fake .git of the fixture with a real repository on main that has a bare remote called origin.
    internal static async Task<(UiFixture Ui, Repo Repo, FakePullRequests Prs)> StartAsync(bool withRemote = true, TimeProvider? clock = null)
    {
        var prs = new FakePullRequests();
        var ui = new UiFixture(kbPullRequests: prs, clock: clock);
        await ui.CreateProjectAsync();
        var folder = ui.RepoFolder;
        Directory.Delete(Path.Combine(folder, ".git"), recursive: true);
        // The repository is copied from a template built once per test host (with the bare remote when one is asked for).
        var template = await Autopilot.TestSupport.RepoTemplates.GetAsync(
            new Dictionary<string, string> { ["README.md"] = "# Demo\n" },
            new Autopilot.TestSupport.RepoTemplateOptions(
                UserName: "Pat Person",
                UserEmail: "pat@example.test",
                LongPaths: false,
                ExtraConfig: new Dictionary<string, string> { ["core.autocrlf"] = "false" },
                BareRemote: withRemote,
                CommitMessage: "chore: start"));
        var remote = Path.Combine(Path.GetDirectoryName(folder)!, "remote.git");
        Autopilot.TestSupport.RepoTemplates.Copy(template, folder, withRemote ? remote : null);

        return (ui, new Repo(folder, remote), prs);
    }

    private static object Body(string path = Path1, string title = "Alpha", string? version = null, string markdown = "Body A\n") =>
        new { path, title, kind = "rule", tags = new[] { "x" }, markdown, version };

    private static string RemoteHeads(Repo repo) => Git(repo.Remote, "for-each-ref", "--format=%(refname:short) %(objectname:short)", "refs/heads");

    [Fact]
    public async Task Saving_an_entry_commits_on_the_branch_pushes_it_and_opens_one_draft_pull_request()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        var mainBefore = Git(repo.Remote, "rev-parse", "main");

        var (status, body) = await ui.SendAsync(HttpMethod.Post, Entry, Body());

        Assert.Equal(HttpStatusCode.Created, status);
        var update = body.GetProperty("update");
        Assert.Equal("pull-request", update.GetProperty("mode").GetString());
        Assert.Equal(Branch, update.GetProperty("branch").GetString());
        Assert.Equal(42, update.GetProperty("number").GetInt32());
        Assert.Equal(Path1, update.GetProperty("files")[0].GetProperty("path").GetString());
        // The base branch and the project's checked-out branch are untouched; the file is only on the branch.
        Assert.Equal(mainBefore, Git(repo.Remote, "rev-parse", "main"));
        Assert.Equal("main", Git(repo.Folder, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.False(File.Exists(Path.Combine(repo.Folder, Path1)));
        Assert.Contains("Body A", Git(repo.Remote, "show", $"{Branch}:{Path1}"));
        // The commit is the person's own git identity, with a conventional title.
        Assert.Equal("Pat Person <pat@example.test>", Git(repo.Remote, "log", "-1", "--format=%an <%ae>", Branch));
        Assert.StartsWith("docs(kb): add knowledge entry", Git(repo.Remote, "log", "-1", "--format=%s", Branch));
        var request = Assert.Single(prs.Requests);
        Assert.Equal(Branch, request.Branch);
        Assert.Equal("main", request.BaseBranch);
        Assert.Equal("docs(kb): knowledge base updates", request.Title);
        Assert.Contains(Path1, request.Body);
        // The page's list shows the file as pending in the pull request.
        var (_, tree) = await ui.GetAsync("/api/projects/demo/kb/tree");
        Assert.Equal(42, tree.GetProperty("pending").GetProperty("number").GetInt32());
        Assert.Contains("Alpha", tree.ToString());
    }

    [Fact]
    public async Task A_second_save_adds_a_commit_to_the_same_branch_and_updates_the_same_pull_request()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        await ui.SendAsync(HttpMethod.Post, Entry, Body());
        // The page reads the pending entry from the branch, so its version is the one to edit with.
        var (_, loaded) = await ui.GetAsync($"{Entry}?path={Path1}");
        Assert.Equal(42, loaded.GetProperty("pending").GetProperty("number").GetInt32());

        var (status, body) = await ui.SendAsync(HttpMethod.Put, Entry, Body(version: loaded.GetProperty("version").GetString(), markdown: "Body B\n"));
        var (_, other) = await ui.SendAsync(HttpMethod.Post, Entry, Body("docs/knowledge/rules/b.md", "Beta"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(42, body.GetProperty("update").GetProperty("number").GetInt32());
        Assert.Equal(3, int.Parse(Git(repo.Remote, "rev-list", "--count", $"main..{Branch}")));
        Assert.Equal(3, prs.Requests.Count);
        Assert.All(prs.Requests, r => Assert.Equal(Branch, r.Branch));
        Assert.Equal(2, other.GetProperty("update").GetProperty("files").GetArrayLength());
        Assert.Contains("Body B", Git(repo.Remote, "show", $"{Branch}:{Path1}"));
        Assert.Single(RemoteHeads(repo).Split('\n'), l => l.StartsWith(Branch, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Accepting_a_proposal_writes_it_on_the_branch_and_marks_it_accepted()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        var proposal = new KbProposalStore(ui.Workspace, "demo").Add(new KbProposal(KbProposalKind.NewEntry, "docs/knowledge/rules/p.md", "# P\n\nText.\n", ["7"], "Learned it."))!;

        var (status, body) = await ui.PostAsync($"/api/projects/demo/kb/proposals/{proposal.Id}/accept");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("accepted", body.GetProperty("status").GetString());
        Assert.Equal(42, body.GetProperty("update").GetProperty("number").GetInt32());
        Assert.Contains("Text.", Git(repo.Remote, "show", $"{Branch}:docs/knowledge/rules/p.md"));
        Assert.False(File.Exists(Path.Combine(repo.Folder, "docs/knowledge/rules/p.md")));
        Assert.Single(prs.Requests);
    }

    [Fact]
    public async Task A_decision_record_goes_to_the_same_branch_and_the_list_marks_it_pending()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);

        var (status, body) = await ui.PostAsync("/api/projects/demo/decisions/record", new { title = "Use a branch" });
        var (_, list) = await ui.GetAsync("/api/projects/demo/decisions");

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal(42, body.GetProperty("update").GetProperty("number").GetInt32());
        Assert.Contains("Use a branch", Git(repo.Remote, "show", $"{Branch}:docs/adr/0001-use-a-branch.md"));
        Assert.True(list.GetProperty("pullRequest").GetBoolean());
        Assert.Equal(JsonValueKindNull, list.GetProperty("changed").ValueKind);
        Assert.Equal("docs/adr/0001-use-a-branch.md", list.GetProperty("pending").GetProperty("files")[0].GetProperty("path").GetString());
        Assert.Equal("0001", list.GetProperty("items")[0].GetProperty("number").GetString());
        Assert.DoesNotContain("uncommitted", list.GetProperty("note").GetString());
        Assert.Single(prs.Requests);
    }

    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;

    [Fact]
    public async Task After_the_pull_request_is_squash_merged_the_page_shows_nothing_pending_and_the_next_save_opens_a_new_pull_request()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        await ui.SendAsync(HttpMethod.Post, Entry, Body());
        // A person squash-merges the pull request into the base branch.
        Git(repo.Folder, "fetch", "-q", "origin");
        Git(repo.Folder, "merge", "-q", "--squash", $"origin/{Branch}");
        Git(repo.Folder, "commit", "-q", "-m", "docs: merge the knowledge updates (#42)");
        Git(repo.Folder, "push", "-q", "origin", "main");

        var (_, tree) = await ui.GetAsync("/api/projects/demo/kb/tree");
        var (status, body) = await ui.SendAsync(HttpMethod.Post, Entry, Body("docs/knowledge/rules/b.md", "Beta"));

        Assert.Equal(JsonValueKindNull, tree.GetProperty("pending").ValueKind);
        Assert.Equal(HttpStatusCode.Created, status);
        var files = body.GetProperty("update").GetProperty("files");
        Assert.Equal(1, files.GetArrayLength());
        Assert.Equal("docs/knowledge/rules/b.md", files[0].GetProperty("path").GetString());
        Assert.DoesNotContain(Path1, prs.Requests.Last().Body);
    }

    [Fact]
    public async Task After_a_squash_merge_and_a_later_change_of_the_same_file_on_the_base_branch_nothing_is_pending_and_the_next_save_works()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        await ui.SendAsync(HttpMethod.Post, Entry, Body());
        // A person squash-merges pull request #42, then another pull request changes the same file on the base branch.
        Git(repo.Folder, "fetch", "-q", "origin");
        Git(repo.Folder, "merge", "-q", "--squash", $"origin/{Branch}");
        Git(repo.Folder, "commit", "-q", "-m", "docs: merge the knowledge updates (#42)");
        File.AppendAllText(Path.Combine(repo.Folder, Path1), "A line added later on main.\n");
        Git(repo.Folder, "commit", "-q", "-am", "docs: add a line (#43)");
        Git(repo.Folder, "push", "-q", "origin", "main");
        prs.Closed.Add(42);

        // A plain read never asks the pull request host, so this one is the page's "Check the pull request again".
        var (_, tree) = await ui.GetAsync("/api/projects/demo/kb/tree?refresh=true");
        var (_, again) = await ui.GetAsync("/api/projects/demo/kb/tree");
        var (status, body) = await ui.SendAsync(HttpMethod.Post, Entry, Body("docs/knowledge/rules/b.md", "Beta"));

        Assert.Equal(JsonValueKindNull, tree.GetProperty("pending").ValueKind);
        Assert.Equal(JsonValueKindNull, again.GetProperty("pending").ValueKind);
        // The merged pull request is asked about once; its answer is kept with the branch head.
        Assert.Equal([42], prs.StateQueries);
        Assert.Equal(HttpStatusCode.Created, status);
        var update = body.GetProperty("update");
        Assert.Equal(43, update.GetProperty("number").GetInt32());
        var files = update.GetProperty("files");
        Assert.Equal(1, files.GetArrayLength());
        Assert.Equal("docs/knowledge/rules/b.md", files[0].GetProperty("path").GetString());
        // The branch keeps the base branch's newer copy, and the push was a fast-forward of the remote branch.
        Assert.Contains("A line added later on main.", Git(repo.Remote, "show", $"{Branch}:{Path1}"));
        var (_, after) = await ui.GetAsync("/api/projects/demo/kb/tree");
        Assert.Equal(43, after.GetProperty("pending").GetProperty("number").GetInt32());
        Assert.Equal(1, after.GetProperty("pending").GetProperty("files").GetArrayLength());
    }

    [Fact]
    public async Task A_failed_pull_request_says_the_change_is_on_the_branch_and_the_next_save_publishes_it()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        prs.Failure = new InvalidOperationException("gh is not signed in");

        var (status, body) = await ui.SendAsync(HttpMethod.Post, Entry, Body());

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("committed and pushed", body.ToString());
        Assert.Contains("gh is not signed in", body.ToString());
        Assert.Contains(Branch, RemoteHeads(repo));
        prs.Failure = null;
        var (next, saved) = await ui.SendAsync(HttpMethod.Post, Entry, Body("docs/knowledge/rules/b.md", "Beta"));
        Assert.Equal(HttpStatusCode.Created, next);
        Assert.Equal(2, saved.GetProperty("update").GetProperty("files").GetArrayLength());
    }

    [Fact]
    public async Task A_refused_write_leaves_nothing_on_the_branch()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        await ui.SendAsync(HttpMethod.Post, Entry, Body());

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Entry, Body(version: "stale"));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal(1, int.Parse(Git(repo.Remote, "rev-list", "--count", $"main..{Branch}")));
        Assert.Single(prs.Requests);
    }

    [Fact]
    public async Task Deleting_an_entry_that_is_only_on_the_base_branch_commits_the_deletion_to_the_branch()
    {
        var (ui, repo, _) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        Directory.CreateDirectory(Path.Combine(repo.Folder, "docs/knowledge/rules"));
        File.WriteAllText(Path.Combine(repo.Folder, Path1), "---\ntitle: Old\nkind: rule\n---\nOld\n");
        Git(repo.Folder, "add", "--all");
        Git(repo.Folder, "commit", "-q", "-m", "docs: add a");
        Git(repo.Folder, "push", "-q", "origin", "main");
        var (_, loaded) = await ui.GetAsync($"{Entry}?path={Path1}");

        var (status, body) = await ui.SendAsync(HttpMethod.Delete, $"{Entry}?path={Path1}&version={loaded.GetProperty("version").GetString()}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("deleted", body.GetProperty("update").GetProperty("files")[0].GetProperty("state").GetString());
        Assert.True(File.Exists(Path.Combine(repo.Folder, Path1)));
    }

    [Fact]
    public async Task A_project_without_a_remote_keeps_the_change_as_an_uncommitted_file_and_lists_it()
    {
        var (ui, repo, prs) = await StartAsync(withRemote: false);
        await using var _ = new GitCleanup(ui);

        var (status, body) = await ui.SendAsync(HttpMethod.Post, Entry, Body());

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("working-tree", body.GetProperty("update").GetProperty("mode").GetString());
        Assert.Equal(Path1, body.GetProperty("update").GetProperty("files")[0].GetProperty("path").GetString());
        Assert.True(File.Exists(Path.Combine(repo.Folder, Path1)));
        Assert.Empty(prs.Requests);
        var (_, list) = await ui.GetAsync("/api/projects/demo/decisions");
        Assert.False(list.GetProperty("pullRequest").GetBoolean());
        Assert.Contains("uncommitted", list.GetProperty("note").GetString());
    }

    [Fact]
    public async Task A_project_without_a_publisher_keeps_the_change_as_an_uncommitted_file()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.SendAsync(HttpMethod.Post, Entry, Body());

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("working-tree", body.GetProperty("update").GetProperty("mode").GetString());
        Assert.True(File.Exists(Path.Combine(ui.RepoFolder, Path1)));
    }

    // ----- #835: refresh an out-of-date proposal, Edit and accept -----

    private const string Original = "# A\n\none\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\n";
    private const string StaleDiff = "@@ -3,2 +3,2 @@\n-one\n+ONE\n two\n";
    private const string Props = "/api/projects/demo/kb/proposals";

    private static void Commit(Repo repo, string text)
    {
        var full = Path.Combine(repo.Folder, Path1);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        Git(repo.Folder, "add", "--all");
        Git(repo.Folder, "commit", "-q", "-m", "docs: change a");
    }

    // A file at its base version, a proposal written against it, then the file changed on main.
    private static async Task<(UiFixture Ui, Repo Repo, FakePullRequests Prs, KbProposal Proposal)> StaleAsync(string current, string diff = StaleDiff, string reason = "Task 5 changed it.")
    {
        var (ui, repo, prs) = await StartAsync();
        Commit(repo, Original);
        // The base commit is given: left empty, the refresh finds it by the creation time, which is whole seconds, and picks the later commit made in the same second.
        var baseCommit = Git(repo.Folder, "rev-parse", "HEAD").Trim();
        var proposal = new KbProposalStore(ui.Workspace, "demo").Add(new KbProposal(KbProposalKind.ChangeEntry, Path1, diff, ["5"], reason), baseCommit: baseCommit)!;
        Commit(repo, current);
        return (ui, repo, prs, proposal);
    }

    [Fact]
    public async Task A_stale_change_that_merges_cleanly_becomes_acceptable_after_Refresh_and_Accept_writes_the_merged_text_to_the_branch()
    {
        var (ui, repo, _, proposal) = await StaleAsync(Original.Replace("two", "TWO", StringComparison.Ordinal).Replace("ten", "TEN", StringComparison.Ordinal).Replace("# A", "# Alpha", StringComparison.Ordinal));
        await using var _ = new GitCleanup(ui);
        var (_, before) = await ui.GetAsync(Props);
        Assert.Equal(JsonValueKind.String, before[0].GetProperty("cannotApply").ValueKind);

        var (status, refreshed) = await ui.PostAsync($"{Props}/{proposal.Id}/refresh");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("merged", refreshed.GetProperty("refresh").GetString());
        Assert.Equal(JsonValueKind.Null, refreshed.GetProperty("cannotApply").ValueKind);
        Assert.Equal(2, refreshed.GetProperty("revision").GetInt32());
        Assert.NotEqual(JsonValueKind.Null, refreshed.GetProperty("refreshedAt").ValueKind);
        var (_, list) = await ui.GetAsync(Props);
        Assert.Equal(JsonValueKind.Null, list[0].GetProperty("cannotApply").ValueKind);
        // Refresh wrote no knowledge file.
        Assert.DoesNotContain("ONE", File.ReadAllText(Path.Combine(repo.Folder, Path1)));

        var (accepted, _) = await ui.PostAsync($"{Props}/{proposal.Id}/accept");

        Assert.Equal(HttpStatusCode.OK, accepted);
        var written = Git(repo.Remote, "show", $"{Branch}:{Path1}");
        Assert.Contains("# Alpha", written);
        Assert.Contains("ONE", written);
        Assert.Contains("TEN", written);
        Assert.Contains("TWO", written);
    }

    [Fact]
    public async Task A_conflicting_change_stays_unchanged_on_Refresh_and_Edit_and_accept_commits_the_edited_text()
    {
        var (ui, repo, _, proposal) = await StaleAsync(Original.Replace("one", "uno", StringComparison.Ordinal));
        await using var _ = new GitCleanup(ui);

        var (status, outcome) = await ui.PostAsync($"{Props}/{proposal.Id}/refresh");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("conflict", outcome.GetProperty("refresh").GetString());
        Assert.Equal(StaleDiff, new KbProposalStore(ui.Workspace, "demo").Get(proposal.Id)!.Content);
        var (_, list) = await ui.GetAsync(Props);
        Assert.True(list[0].GetProperty("conflict").GetBoolean());

        var (_, edit) = await ui.GetAsync($"{Props}/{proposal.Id}/edit");
        Assert.Contains("uno", edit.GetProperty("text").GetString());
        Assert.Equal(["ONE"], edit.GetProperty("addedLines").EnumerateArray().Select(e => e.GetString()));
        var edited = edit.GetProperty("text").GetString()!.Replace("uno", "UNO!", StringComparison.Ordinal);

        var (saved, body) = await ui.PostAsync($"{Props}/{proposal.Id}/edit-accept", new { text = edited, version = edit.GetProperty("version").GetString() });

        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.Equal("accepted", body.GetProperty("status").GetString());
        Assert.Contains("UNO!", Git(repo.Remote, "show", $"{Branch}:{Path1}"));
        var done = new KbProposalStore(ui.Workspace, "demo").Get(proposal.Id)!;
        Assert.True(done.Edited);
        Assert.Equal(KbProposalStatus.Accepted, done.Status);
    }

    [Fact]
    public async Task A_malformed_diff_lists_its_added_lines_and_Refresh_reports_malformed()
    {
        var (ui, _, _, proposal) = await StaleAsync(Original.Replace("ten", "TEN", StringComparison.Ordinal), "@@ -3,1 +3,1 @@\n?oops\n+added line\n");
        await using var _ = new GitCleanup(ui);

        var (_, list) = await ui.GetAsync(Props);
        Assert.True(list[0].GetProperty("malformed").GetBoolean());
        Assert.Equal(["added line"], list[0].GetProperty("addedLines").EnumerateArray().Select(e => e.GetString()));

        var (status, outcome) = await ui.PostAsync($"{Props}/{proposal.Id}/refresh");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("malformed", outcome.GetProperty("refresh").GetString());
    }

    [Fact]
    public async Task Edit_and_accept_with_a_stale_version_is_a_409_and_empty_text_is_a_400_and_nothing_is_written()
    {
        var (ui, repo, _, proposal) = await StaleAsync(Original.Replace("one", "uno", StringComparison.Ordinal));
        await using var _ = new GitCleanup(ui);

        var (stale, _) = await ui.PostAsync($"{Props}/{proposal.Id}/edit-accept", new { text = "x\n", version = "old" });
        var (empty, _) = await ui.PostAsync($"{Props}/{proposal.Id}/edit-accept", new { text = " ", version = "old" });

        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Equal(HttpStatusCode.BadRequest, empty);
        Assert.Equal(KbProposalStatus.Pending, new KbProposalStore(ui.Workspace, "demo").Get(proposal.Id)!.Status);
        Assert.DoesNotContain(Branch, Git(repo.Remote, "for-each-ref", "refs/heads"));
    }

    [Fact]
    public async Task Refresh_of_a_new_entry_is_a_400_and_one_with_no_earlier_version_is_a_409_that_changes_nothing()
    {
        var (ui, repo, _) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        var store = new KbProposalStore(ui.Workspace, "demo");
        var fresh = store.Add(new KbProposal(KbProposalKind.NewEntry, Path1, "# N\n", ["1"]))!;
        Commit(repo, Original);
        // Written long before any commit of the file, so no earlier version exists.
        var old = new KbProposalStore(ui.Workspace, "demo", () => new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var orphan = old.Add(new KbProposal(KbProposalKind.ChangeEntry, Path1, "@@ -3,1 +3,1 @@\n-was here\n+zzz\n", ["1"]), null, "")!;

        var (newEntry, _) = await ui.PostAsync($"{Props}/{fresh.Id}/refresh");
        var (missing, _) = await ui.PostAsync($"{Props}/999/refresh");

        Assert.Equal(HttpStatusCode.BadRequest, newEntry);
        Assert.Equal(HttpStatusCode.NotFound, missing);
        Assert.Equal(HttpStatusCode.Conflict, (await ui.PostAsync($"{Props}/{orphan.Id}/refresh")).Status);
        Assert.Equal(orphan.Content, store.Get(orphan.Id)!.Content);
    }

    [Fact]
    public async Task Reject_works_on_out_of_date_conflict_malformed_and_refreshed_proposals()
    {
        var (ui, repo, _, stale) = await StaleAsync(Original.Replace("one", "uno", StringComparison.Ordinal));
        await using var _ = new GitCleanup(ui);
        var store = new KbProposalStore(ui.Workspace, "demo");
        var conflict = stale;
        await ui.PostAsync($"{Props}/{conflict.Id}/refresh");
        var malformed = store.Add(new KbProposal(KbProposalKind.ChangeEntry, Path1, "@@ -3,1 +3,1 @@\n?oops\n", ["5"]))!;
        Commit(repo, Original.Replace("one", "uno", StringComparison.Ordinal).Replace("ten", "TEN", StringComparison.Ordinal));
        var refreshable = store.Add(new KbProposal(KbProposalKind.ChangeEntry, Path1, "@@ -6,1 +6,1 @@\n-four\n+FOUR\n", ["5"]))!;
        store.Refresh(refreshable.Id, "@@ -6,1 +6,1 @@\n-four\n+FOUR\n", "abc");

        foreach (var p in new[] { conflict, malformed, refreshable })
        {
            var (status, body) = await ui.PostAsync($"{Props}/{p.Id}/reject");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("rejected", body.GetProperty("status").GetString());
        }

        Assert.Empty((await ui.GetAsync(Props)).Body.EnumerateArray());
    }
}
