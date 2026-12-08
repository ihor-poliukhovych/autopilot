using System.Net;
using System.Text.Json;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 321: the project checklist. Done is derived from state that exists (config, knowledge base, setup warning);
/// only skipped is stored, per project in the registry settings. No real agent runs here.
/// </summary>
public sealed class ProjectChecklistTests
{
    private static object Draft(UiFixture ui, string? branchTemplate = null) => new
    {
        key = "demo",
        displayName = "Demo",
        repositoryFolder = ui.RepoFolder,
        baseBranch = "main",
        buildCommand = "make",
        testCommand = "make test",
        writablePaths = new[] { "src/**" },
        riskPaths = new[] { "**/*.csproj" },
        taskSource = "local",
        ado = new { },
        branchTemplate,
    };

    private static async Task<UiFixture> NewProjectAsync(string? branchTemplate = null)
    {
        var ui = new UiFixture { BaseCommit = "c1" };
        var (status, _) = await ui.PostAsync("/api/projects", Draft(ui, branchTemplate));
        Assert.Equal(HttpStatusCode.Created, status);
        return ui;
    }

    private static string StateOf(JsonElement view, string id) =>
        view.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id).GetProperty("state").GetString()!;

    [Fact]
    public async Task A_new_project_lists_the_four_items_in_order_and_is_visible_while_one_is_open()
    {
        await using var ui = await NewProjectAsync();

        var (status, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["conventions", "style-rule", "repo-assets", "doctor"], view.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()));
        Assert.Equal(["Conventions confirmed", "Style rule accepted", "Repository assets reviewed", "Doctor passes"], view.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()));
        Assert.True(view.GetProperty("visible").GetBoolean());
        Assert.Equal("done", StateOf(view, "conventions")); // ADR 0105: no history, so the auto setup keeps the defaults on purpose
        Assert.Equal("open", StateOf(view, "style-rule"));
        Assert.Equal("done", StateOf(view, "repo-assets")); // the fixture repository has no agent files
        Assert.Equal("done", StateOf(view, "doctor")); // valid config, no setup warning
    }

    [Fact]
    public async Task A_naming_template_in_the_config_marks_the_conventions_done()
    {
        await using var ui = await NewProjectAsync(branchTemplate: "task/{id}");

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("done", StateOf(view, "conventions"));
    }

    [Fact]
    public async Task An_accepted_code_style_proposal_marks_the_style_rule_done()
    {
        await using var ui = await NewProjectAsync();
        var store = new KbProposalStore(ui.Workspace, "demo");
        var added = store.Add(new KbProposal(KbProposalKind.NewEntry, OnboardingProposalKinds.CodeStyle.TargetPath, "# Code style\nUse tabs.", ["code-style-rule"]))!;
        var (_, pending) = await ui.GetAsync("/api/projects/demo/checklist");
        Assert.Equal("open", StateOf(pending, "style-rule")); // a pending proposal is not an accepted rule

        store.Accept(added.Id);
        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("done", StateOf(view, "style-rule"));
    }

    [Fact]
    public async Task Repository_agent_files_keep_the_item_open_until_they_are_turned_on()
    {
        await using var ui = await NewProjectAsync();
        File.WriteAllText(Path.Combine(ui.RepoFolder, "CLAUDE.md"), "# rules");

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("open", StateOf(view, "repo-assets"));
    }

    [Fact]
    public async Task An_active_setup_warning_keeps_the_doctor_item_open()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        var defaults = ui.Checker.Lines;
        ui.Checker.Lines = r => [.. defaults(r).Select(l => l.Name is "build command" or "test command" && !r.SkipBuild ? l with { Status = CheckLine.Fail, Detail = "failed" } : l)];
        var body = new { key = "demo", displayName = "Demo", repositoryFolder = ui.RepoFolder, baseBranch = "main", buildCommand = "make", testCommand = "make test", writablePaths = new[] { "src/**" }, riskPaths = new[] { "**/*.csproj" }, taskSource = "local", ado = new { }, addWithoutBuild = true };
        await ui.PostAsync("/api/projects", body);

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("open", StateOf(view, "doctor"));
    }

    [Fact]
    public async Task Skipping_every_open_item_hides_the_checklist_and_keeps_the_other_settings()
    {
        await using var ui = await NewProjectAsync();
        var registry = new ProjectRegistry(ui.Workspace);
        registry.Update("demo", new ProjectUpdate(SettingsJson: """{"other":1}"""));

        var (s1, _) = await ui.PostAsync("/api/projects/demo/checklist/conventions/skip", new { });
        var (s2, view) = await ui.PostAsync("/api/projects/demo/checklist/style-rule/skip", new { });

        Assert.Equal(HttpStatusCode.OK, s1);
        Assert.Equal(HttpStatusCode.OK, s2);
        Assert.False(view.GetProperty("visible").GetBoolean());
        Assert.Equal("skipped", StateOf(view, "conventions"));
        Assert.Equal("skipped", StateOf(view, "style-rule"));
        var settings = registry.Get("demo")!.SettingsJson;
        Assert.Contains("\"other\":1", settings, StringComparison.Ordinal);
        Assert.Equal(["conventions", "style-rule"], ProjectChecklist.SkippedOf(registry.Get("demo")!));
        var (_, again) = await ui.GetAsync("/api/projects/demo/checklist");
        Assert.False(again.GetProperty("visible").GetBoolean()); // stored per project, read again from the workspace
    }

    [Fact]
    public async Task Restoring_a_skipped_item_shows_the_checklist_again()
    {
        await using var ui = await NewProjectAsync();
        await ui.PostAsync("/api/projects/demo/auto-setup/ok", new { });
        var (_, hidden) = await ui.PostAsync("/api/projects/demo/checklist/style-rule/skip", new { });
        Assert.False(hidden.GetProperty("visible").GetBoolean());

        var (_, view) = await ui.PostAsync("/api/projects/demo/checklist/style-rule/restore", new { });

        Assert.True(view.GetProperty("visible").GetBoolean());
        Assert.Equal("open", StateOf(view, "style-rule"));
    }

    [Fact]
    public async Task An_item_that_is_done_stays_done_when_it_was_also_skipped()
    {
        await using var ui = await NewProjectAsync();
        await ui.PostAsync("/api/projects/demo/checklist/doctor/skip", new { });

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("done", StateOf(view, "doctor"));
    }

    [Fact]
    public async Task An_unknown_item_id_is_refused_and_nothing_is_stored()
    {
        await using var ui = await NewProjectAsync();

        var (status, body) = await ui.PostAsync("/api/projects/demo/checklist/nope/skip", new { });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("There is no checklist item", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(ProjectChecklist.SkippedOf(new ProjectRegistry(ui.Workspace).Get("demo")!));
    }

    [Fact]
    public async Task An_unknown_project_is_not_found()
    {
        await using var ui = new UiFixture();

        var (status, _) = await ui.GetAsync("/api/projects/missing/checklist");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Adding_a_project_runs_the_auto_setup_and_its_summary_shows_until_ok()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "CLAUDE.md"), "# rules");
        await ui.PostAsync("/api/projects", Draft(ui));

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("done", StateOf(view, "repo-assets"));
        Assert.Equal("done", StateOf(view, "conventions")); // no history: the defaults, on purpose
        Assert.Contains("Set up automatically", view.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "repo-assets").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal("rules", Core.Config.ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).RepoAssets);
        Assert.True(view.GetProperty("autoSetup").GetProperty("decisions").GetArrayLength() >= 2);

        var (_, ok) = await ui.PostAsync("/api/projects/demo/auto-setup/ok", new { });
        Assert.True(ok.GetProperty("autoSetup").GetProperty("acknowledged").GetBoolean());
    }

    [Fact]
    public async Task Undo_puts_the_repository_files_off_again_and_reopens_the_item()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "CLAUDE.md"), "# rules");
        await ui.PostAsync("/api/projects", Draft(ui));

        var (status, view) = await ui.PostAsync("/api/projects/demo/auto-setup/undo", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("open", StateOf(view, "repo-assets"));
        Assert.Equal("none", Core.Config.ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).RepoAssets);

        var (_, again) = await ui.PostAsync("/api/projects/demo/auto-setup", new { });
        Assert.Equal("done", StateOf(again, "repo-assets"));
    }

    [Fact]
    public async Task A_rule_file_with_a_secret_stays_off_and_the_item_says_why()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "CLAUDE.md"), "token ghp_abcdefghijklmnopqrstuvwxyz0123456789");
        await ui.PostAsync("/api/projects", Draft(ui));

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("open", StateOf(view, "repo-assets"));
        Assert.Contains("could not decide", view.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "repo-assets").GetProperty("detail").GetString(), StringComparison.Ordinal);
    }
}
