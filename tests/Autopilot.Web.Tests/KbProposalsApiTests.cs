using System.Net;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web.Tests;

/// <summary>The knowledge proposals review: list, accept, reject, unknown id, empty list and the page wiring.</summary>
public sealed class KbProposalsApiTests
{
    private const string Base = "/api/projects/demo/kb/proposals";

    private static KbProposalStore Store(UiFixture ui) => new(ui.Workspace, "demo");

    private static KbProposal Add(UiFixture ui, string target = "docs/knowledge/a.md", KbProposalKind kind = KbProposalKind.NewEntry, string content = "# A\n\nText.\n") =>
        Store(ui).Add(new KbProposal(kind, target, content, ["7", "9"], "Learned it."))!;

    [Fact]
    public async Task An_empty_list_returns_no_proposals()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.GetAsync(Base);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(body.EnumerateArray());
    }

    [Fact]
    public async Task List_returns_pending_proposals_with_target_content_and_source_tasks()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var kept = Add(ui);
        var done = Add(ui, "docs/knowledge/b.md");
        Store(ui).Reject(done.Id);

        var (_, body) = await ui.GetAsync(Base);

        var item = Assert.Single(body.EnumerateArray());
        Assert.Equal(kept.Id, item.GetProperty("id").GetInt64());
        Assert.Equal("docs/knowledge/a.md", item.GetProperty("targetPath").GetString());
        Assert.Equal("# A\n\nText.\n", item.GetProperty("content").GetString());
        Assert.Equal(["7", "9"], item.GetProperty("sourceTaskIds").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task List_gives_the_diff_of_a_change()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var diff = "@@ -1,1 +1,1 @@\n-old\n+new\n";
        Add(ui, kind: KbProposalKind.ChangeEntry, content: diff);

        var (_, body) = await ui.GetAsync(Base);

        Assert.Equal(diff, body[0].GetProperty("diff").GetString());
    }

    [Fact]
    public async Task List_gives_the_result_of_an_applicable_change_and_none_for_one_that_does_not_apply()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = Path.Combine(ui.RepoFolder, "docs", "knowledge");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.md"), "# A\n\nold\n");
        File.WriteAllText(Path.Combine(folder, "b.md"), "# B\n\ncurrent\n");
        Add(ui, kind: KbProposalKind.ChangeEntry, content: "@@ -1,3 +1,3 @@\n # A\n \n-old\n+- new item\n");
        Add(ui, "docs/knowledge/b.md", KbProposalKind.ChangeEntry, "@@ -3,1 +3,1 @@\n-other\n+new\n");

        var (_, body) = await ui.GetAsync(Base);

        var items = body.EnumerateArray().ToDictionary(e => e.GetProperty("targetPath").GetString()!);
        Assert.Contains("- new item", items["docs/knowledge/a.md"].GetProperty("result").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, items["docs/knowledge/b.md"].GetProperty("result").ValueKind);
    }

    [Fact]
    public async Task List_marks_a_change_written_against_an_older_file_as_cannot_apply()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = Path.Combine(ui.RepoFolder, "docs", "knowledge");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "a.md"), "# A\n\ncurrent\n");
        Add(ui, kind: KbProposalKind.ChangeEntry, content: "@@ -3,1 +3,1 @@\n-old\n+new\n");
        Add(ui, "docs/knowledge/b.md");

        var (_, body) = await ui.GetAsync(Base);

        var items = body.EnumerateArray().ToDictionary(e => e.GetProperty("targetPath").GetString()!);
        Assert.Contains("does not apply", items["docs/knowledge/a.md"].GetProperty("cannotApply").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, items["docs/knowledge/b.md"].GetProperty("cannotApply").ValueKind);
    }

    [Fact]
    public async Task Accept_writes_the_file_and_the_proposal_leaves_the_pending_list()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var p = Add(ui);

        var (status, body) = await ui.PostAsync($"{Base}/{p.Id}/accept");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("accepted", body.GetProperty("status").GetString());
        Assert.True(File.Exists(Path.Combine(ui.RepoFolder, "docs", "knowledge", "a.md")));
        Assert.Empty((await ui.GetAsync(Base)).Body.EnumerateArray());
    }

    [Fact]
    public async Task Accept_that_cannot_apply_is_a_clear_409_and_the_proposal_stays_pending()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var p = Add(ui, "src/outside.md");

        var (status, body) = await ui.PostAsync($"{Base}/{p.Id}/accept");

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("outside the knowledge base", body.GetProperty("error").GetString());
        Assert.Single((await ui.GetAsync(Base)).Body.EnumerateArray());
    }

    [Fact]
    public async Task Accepting_twice_is_a_409()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var p = Add(ui);
        await ui.PostAsync($"{Base}/{p.Id}/accept");

        var (status, _) = await ui.PostAsync($"{Base}/{p.Id}/accept");

        Assert.Equal(HttpStatusCode.Conflict, status);
    }

    [Fact]
    public async Task Reject_removes_the_proposal_from_the_pending_list_and_writes_no_file()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var p = Add(ui);

        var (status, body) = await ui.PostAsync($"{Base}/{p.Id}/reject");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("rejected", body.GetProperty("status").GetString());
        Assert.Empty((await ui.GetAsync(Base)).Body.EnumerateArray());
        Assert.False(File.Exists(Path.Combine(ui.RepoFolder, "docs", "knowledge", "a.md")));
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("reject")]
    public async Task An_unknown_id_is_404(string action)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.PostAsync($"{Base}/999/{action}");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public void The_Knowledge_page_shows_diffs_with_buttons_task_links_and_an_empty_state()
    {
        // The page (js/knowledge.js) keeps the proposals view in its right pane; the view itself lives in js/knowledge-proposals.js.
        Assert.Contains("renderProposals", Wwwroot("js/knowledge.js"));
        var js = Wwwroot("js/knowledge-proposals.js");
        Assert.Contains("/kb/proposals", js);
        Assert.Contains("'Accept'", js);
        Assert.Contains("'Reject'", js);
        Assert.Contains("/tasks/", js);
        Assert.Contains("Nothing waits for you", js);
        Assert.Contains("kb-diff", Wwwroot("app.css"));
        Assert.Contains("['knowledge', 'Knowledge', knowledge]", Wwwroot("js/app.js"));
    }

    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }
}
