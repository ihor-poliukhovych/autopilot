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

    private static string Detail(JsonElement view, string id) =>
        view.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id).GetProperty("detail").GetString()!;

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
        Assert.Equal("open", StateOf(view, "doctor")); // valid config, but doctor has not run yet (task 968)
        Assert.Contains("not run yet", Detail(view, "doctor"), StringComparison.Ordinal);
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
        DoctorLastRun.Save(ui.Workspace, "demo", new DoctorLastRun(DateTimeOffset.UtcNow, 0));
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
        DoctorLastRun.Save(ui.Workspace, "demo", new DoctorLastRun(DateTimeOffset.UtcNow, 0));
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
        DoctorLastRun.Save(ui.Workspace, "demo", new DoctorLastRun(DateTimeOffset.UtcNow, 0));
        await ui.PostAsync("/api/projects/demo/checklist/doctor/skip", new { });

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("done", StateOf(view, "doctor"));
    }

    [Fact]
    public async Task Doctor_passes_only_when_the_last_saved_run_had_no_failed_checks()
    {
        await using var ui = await NewProjectAsync();

        DoctorLastRun.Save(ui.Workspace, "demo", new DoctorLastRun(DateTimeOffset.UtcNow, 2));
        var (_, failed) = await ui.GetAsync("/api/projects/demo/checklist");
        DoctorLastRun.Save(ui.Workspace, "demo", new DoctorLastRun(DateTimeOffset.UtcNow, 0));
        var (_, clean) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("open", StateOf(failed, "doctor"));
        Assert.Contains("2 failed check(s)", Detail(failed, "doctor"), StringComparison.Ordinal);
        Assert.Equal("done", StateOf(clean, "doctor"));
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

    [Fact]
    public async Task A_repoAssets_value_a_person_set_later_wins_over_the_old_needs_a_person_decision()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        File.WriteAllText(Path.Combine(ui.RepoFolder, "CLAUDE.md"), "token ghp_abcdefghijklmnopqrstuvwxyz0123456789");
        await ui.PostAsync("/api/projects", Draft(ui));
        var data = ui.Workspace.ProjectFolder("demo");
        Core.Config.ConfigLoader.Save(Core.Config.ConfigLoader.Load(ui.RepoFolder, data) with { RepoAssets = Core.Config.RepoAssets.Rules }, ui.RepoFolder, data);

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("done", StateOf(view, "repo-assets"));
        Assert.DoesNotContain("could not decide", DetailOf(view, "repo-assets"), StringComparison.Ordinal);
    }

    private static string DetailOf(JsonElement view, string id) =>
        view.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id).GetProperty("detail").GetString()!;

    private static string WriteRepoFile(UiFixture ui, string relative)
    {
        var full = Path.Combine(ui.RepoFolder, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "# Style");
        return full;
    }

    [Fact]
    public async Task While_the_analysis_is_off_the_open_style_item_does_not_ask_for_it()
    {
        await using var ui = await NewProjectAsync();

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        var item = view.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "style-rule");
        Assert.Equal("No code style rule yet. Point at the code style document the repository already has, or add docs/knowledge/rules/code-style.md, or skip.", item.GetProperty("detail").GetString());
        Assert.DoesNotContain("Analyze", item.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("link").ValueKind);
    }

    [Fact]
    public async Task A_rule_file_in_the_knowledge_folder_marks_the_style_rule_done()
    {
        await using var ui = await NewProjectAsync();
        WriteRepoFile(ui, "docs/knowledge/rules/code-style.md");

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("done", StateOf(view, "style-rule"));
    }

    [Fact]
    public async Task Pointing_at_an_existing_document_marks_it_done_and_stores_the_path_next_to_other_settings()
    {
        await using var ui = await NewProjectAsync();
        var registry = new ProjectRegistry(ui.Workspace);
        registry.Update("demo", new ProjectUpdate(SettingsJson: """{"other":1}"""));
        WriteRepoFile(ui, "docs/CODE_STYLE.md");

        var (status, view) = await ui.PostAsync("/api/projects/demo/checklist/style-rule/document", new { path = ".\\docs\\CODE_STYLE.md" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("done", StateOf(view, "style-rule"));
        Assert.Equal("The code style document is docs/CODE_STYLE.md.", DetailOf(view, "style-rule"));
        var settings = JsonDocument.Parse(registry.Get("demo")!.SettingsJson).RootElement;
        Assert.Equal(1, settings.GetProperty("other").GetInt32());
        Assert.Equal("docs/CODE_STYLE.md", settings.GetProperty("onboardingChecklist").GetProperty("styleDocument").GetString());
        var (_, skipped) = await ui.PostAsync("/api/projects/demo/checklist/style-rule/skip", new { });
        Assert.Equal("done", StateOf(skipped, "style-rule"));
        var (_, restored) = await ui.PostAsync("/api/projects/demo/checklist/style-rule/restore", new { });
        Assert.Equal("done", StateOf(restored, "style-rule"));
        Assert.Contains("styleDocument", registry.Get("demo")!.SettingsJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "Give the path of the code style document.")]
    [InlineData("   ", "Give the path of the code style document.")]
    [InlineData("../x.md", "Give a path inside the repository, such as docs/CODE_STYLE.md.")]
    [InlineData("docs/../../x.md", "Give a path inside the repository, such as docs/CODE_STYLE.md.")]
    [InlineData("ABSOLUTE", "Give a path inside the repository, such as docs/CODE_STYLE.md.")]
    [InlineData("missing.md", "There is no file missing.md in the repository.")]
    [InlineData("docs", "There is no file docs in the repository.")]
    public async Task A_bad_path_is_refused_and_nothing_is_stored(string path, string message)
    {
        await using var ui = await NewProjectAsync();
        Directory.CreateDirectory(Path.Combine(ui.RepoFolder, "docs"));
        var registry = new ProjectRegistry(ui.Workspace);
        var before = registry.Get("demo")!.SettingsJson;
        if (path == "ABSOLUTE")
        {
            path = Path.Combine(ui.RepoFolder, "CODE_STYLE.md");
        }

        var (status, body) = await ui.PostAsync("/api/projects/demo/checklist/style-rule/document", new { path });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(message, body.ToString(), StringComparison.Ordinal);
        Assert.Equal(before, registry.Get("demo")!.SettingsJson);
    }

    [Fact]
    public async Task Pointing_at_a_document_of_an_unknown_project_is_not_found()
    {
        await using var ui = await NewProjectAsync();

        var (status, _) = await ui.PostAsync("/api/projects/nope/checklist/style-rule/document", new { path = "a.md" });

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task A_pointed_document_that_is_deleted_reopens_the_item()
    {
        await using var ui = await NewProjectAsync();
        var file = WriteRepoFile(ui, "docs/CODE_STYLE.md");
        await ui.PostAsync("/api/projects/demo/checklist/style-rule/document", new { path = "docs/CODE_STYLE.md" });
        File.Delete(file);

        var (_, view) = await ui.GetAsync("/api/projects/demo/checklist");

        Assert.Equal("open", StateOf(view, "style-rule"));
        Assert.Equal("The code style document docs/CODE_STYLE.md is no longer in the repository. Point at another one, or skip.", DetailOf(view, "style-rule"));
    }
}
