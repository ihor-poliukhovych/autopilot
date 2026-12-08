using System.Net;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using static Autopilot.Web.Tests.KbUpdatesApiTests;

namespace Autopilot.Web.Tests;

/// <summary>ADR 0118: with kb.storage = workspace an entry is saved at once in the project's workspace folder and nothing is pushed.</summary>
public sealed class KbWorkspaceStorageTests
{
    private const string Api = "/api/projects/demo/kb";
    private const string Path1 = "docs/knowledge/rules/a.md";

    private static void UseWorkspace(UiFixture ui)
    {
        var data = ui.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Kb = new KbConfig { Storage = KbStorage.Workspace } }, ui.RepoFolder, data);
    }

    private static object Body(string markdown = "Body A\n", string? version = null) =>
        new { path = Path1, title = "Alpha", kind = "rule", tags = new[] { "x" }, markdown, version };

    [Fact]
    public async Task Saving_writes_into_the_workspace_store_and_neither_commits_nor_opens_a_pull_request()
    {
        var (ui, repo, prs) = await StartAsync();
        await using var _ = new GitCleanup(ui);
        UseWorkspace(ui);
        var remoteBefore = Git(repo.Remote, "for-each-ref", "refs/heads");

        var (status, body) = await ui.SendAsync(HttpMethod.Post, Api + "/entry", Body());

        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("workspace", body.GetProperty("update").GetProperty("mode").GetString());
        Assert.True(File.Exists(Path.Combine(KbStorage.WorkspaceRoot(ui.Workspace.ProjectFolder("demo")), Path1)));
        Assert.False(File.Exists(Path.Combine(repo.Folder, Path1)));
        Assert.Empty(prs.Requests);
        Assert.Equal(remoteBefore, Git(repo.Remote, "for-each-ref", "refs/heads"));

        // The page reads the entry back, edits it with its version, and the save button names the action.
        var (_, entry) = await ui.GetAsync($"{Api}/entry?path={Path1}");
        var (put, _) = await ui.SendAsync(HttpMethod.Put, Api + "/entry", Body("Body B\n", entry.GetProperty("version").GetString()));
        Assert.Equal(HttpStatusCode.OK, put);
        var (_, tree) = await ui.GetAsync(Api + "/tree");
        Assert.Equal("workspace", tree.GetProperty("storage").GetProperty("storage").GetString());
        Assert.Equal("Save", tree.GetProperty("storage").GetProperty("saveLabel").GetString());
    }

    [Fact]
    public async Task A_repository_project_names_the_pull_request_on_the_save_button()
    {
        var (ui, _, _) = await StartAsync();
        await using var _ = new GitCleanup(ui);

        var (_, tree) = await ui.GetAsync(Api + "/tree");

        Assert.Equal("repository", tree.GetProperty("storage").GetProperty("storage").GetString());
        Assert.Equal("Save and open a pull request", tree.GetProperty("storage").GetProperty("saveLabel").GetString());
    }
}
