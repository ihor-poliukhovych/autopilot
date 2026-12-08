using System.Net;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web.Tests;

/// <summary>The project skill on the Knowledge page: read, save, and proposals that a person accepts.</summary>
public sealed class ProjectSkillApiTests
{
    private const string Skill = "/api/projects/demo/kb/project-skill";
    private const string Proposals = "/api/projects/demo/kb/proposals";

    private static string SkillFile(UiFixture ui) => ProjectSkill.FilePath(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));

    private static KbProposal Add(UiFixture ui, KbProposalKind kind, string content) =>
        new KbProposalStore(ui.Workspace, "demo").Add(new KbProposal(kind, ProjectSkill.Address, content, ["7"], "Learned it."))!;

    [Fact]
    public async Task Save_writes_next_to_the_settings_and_nothing_into_the_repository()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (_, empty) = await ui.GetAsync(Skill);
        Assert.False(empty.GetProperty("exists").GetBoolean());

        var (status, saved) = await ui.SendAsync(HttpMethod.Put, Skill, new { text = "Ask before publishing.", version = "" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Ask before publishing.\n", saved.GetProperty("text").GetString());
        Assert.Equal("Ask before publishing.\n", File.ReadAllText(SkillFile(ui)));
        Assert.False(File.Exists(Path.Combine(ui.RepoFolder, ".autopilot", ProjectSkill.FileName)));
        var (_, tree) = await ui.GetAsync("/api/projects/demo/kb/tree");
        Assert.True(tree.GetProperty("projectSkill").GetProperty("exists").GetBoolean());
        var (_, context) = await ui.GetAsync("/api/projects/demo/kb/entry?path=system/agent-context");
        Assert.Contains("| Project skill |", context.GetProperty("markdown").GetString());
    }

    [Fact]
    public async Task A_stale_version_is_a_conflict_and_a_credential_is_a_bad_request()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Skill, new { text = "One.", version = "" });

        var (stale, _) = await ui.SendAsync(HttpMethod.Put, Skill, new { text = "Two.", version = "" });
        var (_, current) = await ui.GetAsync(Skill);
        var (secret, _) = await ui.SendAsync(HttpMethod.Put, Skill, new { text = "ghp_abcdefghijklmnopqrstuvwxyz0123456789", version = current.GetProperty("version").GetString() });

        Assert.Equal(HttpStatusCode.Conflict, stale);
        Assert.Equal(HttpStatusCode.BadRequest, secret);
        Assert.Equal("One.\n", File.ReadAllText(SkillFile(ui)));
    }

    [Fact]
    public async Task A_proposed_draft_and_a_proposed_change_apply_only_when_accepted()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var draft = Add(ui, KbProposalKind.NewEntry, "Line one.\n");
        Assert.False(File.Exists(SkillFile(ui)));

        var (accepted, _) = await ui.PostAsync($"{Proposals}/{draft.Id}/accept");
        Assert.Equal(HttpStatusCode.OK, accepted);
        Assert.Equal("Line one.\n", File.ReadAllText(SkillFile(ui)));

        var change = Add(ui, KbProposalKind.ChangeEntry, "@@ -1,1 +1,1 @@\n-Line one.\n+Line two.\n");
        var (_, list) = await ui.GetAsync(Proposals);
        Assert.Contains("Line two.", list[0].GetProperty("result").GetString());
        await ui.PostAsync($"{Proposals}/{change.Id}/accept");

        Assert.Equal("Line two.\n", File.ReadAllText(SkillFile(ui)));
    }

    [Fact]
    public async Task A_change_that_no_longer_fits_is_edited_by_hand()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Skill, new { text = "Current.", version = "" });
        var change = Add(ui, KbProposalKind.ChangeEntry, "@@ -1,1 +1,1 @@\n-Old.\n+New.\n");

        var (_, refreshed) = await ui.PostAsync($"{Proposals}/{change.Id}/refresh");
        var (_, editor) = await ui.GetAsync($"{Proposals}/{change.Id}/edit");
        var (status, _) = await ui.PostAsync($"{Proposals}/{change.Id}/edit-accept", new { text = "Current and new.", version = editor.GetProperty("version").GetString() });

        Assert.Equal("conflict", refreshed.GetProperty("refresh").GetString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Current and new.\n", File.ReadAllText(SkillFile(ui)));
    }
}
