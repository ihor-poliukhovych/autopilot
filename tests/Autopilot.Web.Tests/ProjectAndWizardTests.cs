using System.Net;
using Autopilot.Core.Config;
using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

public sealed class ProjectAndWizardTests
{
    [Fact]
    public async Task A_project_is_created_from_the_wizard_draft_and_listed()
    {
        await using var ui = new UiFixture();
        var created = await ui.CreateProjectAsync();
        Assert.Equal("demo", created.GetProperty("key").GetString());

        var (_, state) = await ui.GetAsync("/api/state");
        Assert.Equal("demo", state.GetProperty("projects")[0].GetProperty("key").GetString());
        Assert.True(state.GetProperty("azureDevOps").GetBoolean());

        var record = new ProjectRegistry(ui.Workspace).Get("demo")!;
        Assert.Equal("local", record.TaskSource);
        var config = ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        Assert.Equal("make test", config.Commands.Test);
        Assert.Equal(MergeConfig.Human, config.Merge.By);
        // Nothing is written into the repository.
        Assert.Equal([".git"], Directory.GetFileSystemEntries(ui.RepoFolder).Select(p => Path.GetFileName(p)!).ToArray());

        // Task 1134, ADR 0147: the wizard only warns about the local publisher; a GitHub remote saves no publisher value.
        File.AppendAllText(Path.Combine(ui.RepoFolder, ".git", "config"), "[remote \"origin\"]\n\turl = https://github.com/o/r.git\n");
        var (_, again) = await ui.PostAsync("/api/projects", ui.Draft("second"));
        Assert.Equal("second", again.GetProperty("key").GetString());
        var saved = File.ReadAllText(ConfigLoader.ConfigPath(ui.RepoFolder, ui.Workspace.ProjectFolder("second")));
        Assert.DoesNotContain("\"publisher\"", saved, StringComparison.Ordinal);
        Assert.Equal("local", ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("second")).Modules.Publisher.Type);
    }

    [Fact]
    public async Task Renaming_a_project_changes_the_display_name_and_never_the_key()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/name", new { displayName = "  Autopilot  " });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Autopilot", body.GetProperty("displayName").GetString());
        Assert.Equal("demo", body.GetProperty("key").GetString());

        var (_, state) = await ui.GetAsync("/api/state");
        var listed = state.GetProperty("projects")[0];
        Assert.Equal("Autopilot", listed.GetProperty("displayName").GetString());
        Assert.Equal("demo", listed.GetProperty("key").GetString());
        Assert.True(listed.TryGetProperty("lastActivity", out _));
        Assert.Equal("Autopilot", new ProjectRegistry(ui.Workspace).Get("demo")!.DisplayName);

        var (blankStatus, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/name", new { displayName = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, blankStatus);
        Assert.Equal("Autopilot", new ProjectRegistry(ui.Workspace).Get("demo")!.DisplayName);
    }

    [Fact]
    public async Task A_duplicate_key_and_a_bad_key_are_refused_with_plain_words()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (status, body) = await ui.PostAsync("/api/projects", ui.Draft("demo"));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("already exists", body.GetProperty("error").GetString(), StringComparison.Ordinal);

        var (badStatus, bad) = await ui.PostAsync("/api/projects", ui.Draft("Bad Key"));
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        Assert.Contains("lower-case", bad.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Creating_is_refused_when_a_check_fails_even_if_the_page_did_not_run_it()
    {
        await using var ui = new UiFixture();
        ui.Checker.Lines = _ => [new CheckLine(CheckLine.Fail, "config", "commands.build is empty", null)];
        var (status, body) = await ui.PostAsync("/api/projects", ui.Draft());
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("config", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(new ProjectRegistry(ui.Workspace).List());
    }

    [Fact]
    public async Task A_step_shows_only_its_own_checks_and_a_plain_fix_when_it_fails()
    {
        await using var ui = new UiFixture();
        ui.Checker.Lines = r =>
        [
            new CheckLine(CheckLine.Ok, "git repository", r.RepositoryFolder),
            new CheckLine(CheckLine.Fail, "base branch", "branch \"dev\" does not exist", "Create it, or set baseBranch in .autopilot/autopilot.json."),
            new CheckLine(CheckLine.Ok, "build command", "make"),
        ];
        var (status, body) = await ui.PostAsync("/api/wizard/check", new { step = 1, draft = ui.Draft() });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("passed").GetBoolean());
        var names = body.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Contains("base branch", names);
        Assert.DoesNotContain("build command", names);
        var branch = body.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "base branch");
        var fix = branch.GetProperty("fix").GetString()!;
        Assert.DoesNotContain("autopilot.json", fix, StringComparison.Ordinal);
        Assert.Contains("branch", fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_build_check_runs_in_step_2_and_not_in_other_steps_and_uses_a_temp_copy_of_the_draft()
    {
        await using var ui = new UiFixture();
        await ui.PostAsync("/api/wizard/check", new { step = 1, draft = ui.Draft() });
        await ui.PostAsync("/api/wizard/check", new { step = 2, draft = ui.Draft() });
        Assert.True(ui.Checker.Requests[0].SkipBuild);
        Assert.False(ui.Checker.Requests[1].SkipBuild);
        Assert.False(Directory.Exists(ui.Checker.Requests[1].DataFolder), "the temp folder is removed afterwards");
    }

    [Fact]
    public async Task A_missing_folder_fails_step_1_without_calling_doctor()
    {
        await using var ui = new UiFixture();
        var draft = new { key = "demo", repositoryFolder = Path.Combine(ui.RepoFolder, "nope"), baseBranch = "main" };
        var (_, body) = await ui.PostAsync("/api/wizard/check", new { step = 1, draft });
        Assert.False(body.GetProperty("passed").GetBoolean());
        Assert.Empty(ui.Checker.Requests);
        Assert.Contains("Type the full path", body.GetProperty("checks")[0].GetProperty("fix").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Defaults_come_from_the_folder()
    {
        await using var ui = new UiFixture();
        var (status, body) = await ui.PostAsync("/api/wizard/defaults", new { folder = ui.RepoFolder, baseBranch = "trunk" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("trunk", body.GetProperty("baseBranch").GetString());
        Assert.Equal("make", body.GetProperty("buildCommand").GetString());
        Assert.Equal("repo", body.GetProperty("key").GetString());
    }

    [Fact]
    public async Task Azure_DevOps_settings_keep_only_variable_names_and_a_pasted_token_is_refused()
    {
        await using var ui = new UiFixture();
        var ado = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "pat", tokenVariable = "AUTOPILOT_ADO_PAT" };
        var (ok, _) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops", ado));
        Assert.Equal(HttpStatusCode.Created, ok);
        var config = ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("shop"));
        Assert.Equal("azure-devops", config.Modules.WorkItems.Type);
        Assert.Equal("AUTOPILOT_ADO_PAT", config.Modules.WorkItems.Settings["tokenVariable"]);

        var pasted = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "pat", tokenVariable = "ghp_abcdefghijklmnopqrstuvwxyz0123456789" };
        var (status, body) = await ui.PostAsync("/api/projects", ui.Draft("shop2", "azure-devops", pasted));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("NAME", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", File.ReadAllText(ConfigLoader.ConfigPath(ui.RepoFolder, ui.Workspace.ProjectFolder("shop"))), StringComparison.Ordinal);
        Assert.Null(new ProjectRegistry(ui.Workspace).Get("shop2"));
    }

    [Fact]
    public async Task The_Azure_DevOps_step_reports_whether_the_variable_is_set_without_reading_its_value()
    {
        await using var ui = new UiFixture();
        var ado = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "pat", tokenVariable = "AUTOPILOT_ADO_PAT" };
        var (_, set) = await ui.PostAsync("/api/wizard/check", new { step = 4, draft = ui.Draft("shop", "azure-devops", ado) });
        var env = set.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "environment");
        Assert.Equal("ok", env.GetProperty("status").GetString());
        Assert.DoesNotContain("\"x\"", env.GetRawText(), StringComparison.Ordinal);

        var other = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "pat", tokenVariable = "AUTOPILOT_OTHER" };
        var (_, unset) = await ui.PostAsync("/api/wizard/check", new { step = 4, draft = ui.Draft("shop", "azure-devops", other) });
        Assert.False(unset.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task The_Azure_DevOps_preview_calls_the_probe_with_the_draft_settings()
    {
        await using var ui = new UiFixture();
        var ado = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "az" };
        var (status, page) = await ui.PostAsync("/api/wizard/azure-devops/preview", new { draft = ui.Draft("shop", "azure-devops", ado), skip = 10 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Fix the login page", page.GetProperty("items")[0].GetProperty("title").GetString());
        Assert.Equal(11, page.GetProperty("total").GetInt32());
        Assert.True(page.GetProperty("hasMore").GetBoolean());
        Assert.Equal(10, ui.Ado.SeenSkip);
        Assert.Equal("azure-devops", ui.Ado.Seen!.Type);
        Assert.Equal("Shop", ui.Ado.Seen.Settings["project"]);
    }

    [Fact]
    public async Task A_new_Azure_DevOps_project_gets_its_own_tag_and_a_set_up_one_keeps_what_it_stores()
    {
        await using var ui = new UiFixture();
        var ado = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "az" };
        var (_, account) = await ui.PostAsync("/api/wizard/azure-devops/account", ui.Draft("shop", "azure-devops", ado));
        Assert.Equal("Ada Agent", account.GetProperty("displayName").GetString());
        Assert.Equal("autopilot-shop", ui.Ado.Seen!.Settings["queryTag"]);

        await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops", ado));
        var folder = ui.Workspace.ProjectFolder("shop");
        IReadOnlyDictionary<string, string> Stored() => ConfigLoader.Load(ui.RepoFolder, folder).Modules.WorkItems.Settings;
        Assert.Equal("autopilot-shop", Stored()["queryTag"]);
        Assert.False(Stored().ContainsKey("query"));

        // An older project: another stored tag stays, and a query the page empties is not brought back.
        var config = ConfigLoader.Load(ui.RepoFolder, folder);
        var settings = new Dictionary<string, string>(config.Modules.WorkItems.Settings) { ["queryTag"] = "old-tag", ["query"] = "SELECT [System.Id] FROM WorkItems" };
        var module = config.Modules.WorkItems with { Settings = settings };
        ConfigLoader.Save(config with { Modules = config.Modules with { WorkItems = module, Publisher = module } }, ui.RepoFolder, folder);
        var (status, saved) = await ui.SendAsync(HttpMethod.Put, "/api/projects/shop/setup", ui.Draft("shop", "azure-devops", ado));

        Assert.True(status == HttpStatusCode.OK, saved.ToString());
        Assert.Equal("old-tag", saved.GetProperty("ado").GetProperty("queryTag").GetString());
        Assert.Equal("old-tag", Stored()["queryTag"]);
        Assert.False(Stored().ContainsKey("query"));

        // The preview reads on top of the saved settings, as the import does.
        await ui.PostAsync("/api/wizard/azure-devops/preview", new { draft = ui.Draft("shop", "azure-devops", ado) });
        Assert.Equal("old-tag", ui.Ado.Seen.Settings["queryTag"]);
    }

    [Fact]
    public async Task Import_needs_an_Azure_DevOps_connection_and_names_the_next_step()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (status, body) = await ui.PostAsync("/api/projects/demo/azure-devops/import", new { dryRun = true });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Connect Azure DevOps", body.GetProperty("error").GetString());
        Assert.Null(ui.Ado.SeenDryRun);
    }

    [Fact]
    public async Task Import_of_a_connected_project_runs_a_dry_run_then_the_real_import()
    {
        await using var ui = new UiFixture();
        var ado = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "az" };
        var (created, _) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops", ado));
        Assert.Equal(HttpStatusCode.Created, created);

        var (_, dry) = await ui.PostAsync("/api/projects/shop/azure-devops/import", new { dryRun = true });
        Assert.True(dry.GetProperty("dryRun").GetBoolean());
        Assert.Equal(3, dry.GetProperty("created").GetInt32());
        var (_, real) = await ui.PostAsync("/api/projects/shop/azure-devops/import", new { dryRun = false });
        Assert.False(real.GetProperty("dryRun").GetBoolean());
        Assert.False(ui.Ado.SeenDryRun);
    }

    [Fact]
    public async Task Import_with_a_release_passes_its_iteration_and_an_unknown_release_imports_nothing()
    {
        await using var ui = new UiFixture();
        var ado = new { organizationUrl = "https://dev.azure.com/acme", project = "Shop", repository = "shop", auth = "az" };
        await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops", ado));

        var (status, body) = await ui.PostAsync("/api/projects/shop/azure-devops/import", new { dryRun = false, release = "9.9" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("9.9", body.GetProperty("error").GetString());
        Assert.Null(ui.Ado.SeenDryRun);

        var folder = ui.Workspace.ProjectFolder("shop");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, folder) with
        {
            Releases = new ReleasesConfig
            {
                Items =
                [
                    new ReleaseConfig { Name = "7.14", Branch = "release/7.14", Iteration = "Shop\\7.14" },
                    new ReleaseConfig { Name = "7.15", Branch = "release/7.15" },
                ],
            },
        }, ui.RepoFolder, folder);

        await ui.PostAsync("/api/projects/shop/azure-devops/import", new { dryRun = true, release = "7.14" });
        Assert.Equal("Shop\\7.14", ui.Ado.SeenIteration);
        await ui.PostAsync("/api/projects/shop/azure-devops/import", new { dryRun = true, release = "7.15" });
        Assert.Null(ui.Ado.SeenIteration);
        await ui.PostAsync("/api/projects/shop/azure-devops/import", new { dryRun = true });
        Assert.Null(ui.Ado.SeenIteration);
    }

    [Fact]
    public async Task Settings_are_saved_through_the_same_draft_and_bad_values_change_nothing()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (_, draft) = await ui.GetAsync("/api/projects/demo/setup");
        Assert.Equal("human", draft.GetProperty("mergeBy").GetString());

        var changed = new Dictionary<string, object?>
        {
            ["buildCommand"] = "make all", ["testCommand"] = "make check", ["baseBranch"] = "main", ["trust"] = "safe",
            ["identity"] = new { name = "Robot", email = "robot@example.org" },
            ["implementer"] = new { model = "opus", maxToolCalls = 80 },
            ["writablePaths"] = new[] { "src/**", "docs/**" },
        };
        var (status, saved) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", changed);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("safe", saved.GetProperty("trust").GetString());
        var config = ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        Assert.Equal("Robot", config.Identity!.Name);
        Assert.Equal("opus", config.Roles.Implementer.Model);
        Assert.Equal(80, config.Roles.Implementer.MaxToolCalls);
        Assert.Equal(["src/**", "docs/**"], config.WritablePaths);

        var (badStatus, bad) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", new { buildCommand = "make", testCommand = "make", baseBranch = "main", trust = "everything", identity = new { name = "R", email = "no spaces@x" } });
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        Assert.True(bad.GetProperty("problems").GetArrayLength() >= 2);
        Assert.Equal("safe", ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).Trust);
    }

    private static async Task<System.Text.Json.Nodes.JsonNode> LoadDraftAsync(UiFixture ui)
    {
        var (_, current) = await ui.GetAsync("/api/projects/demo/setup");
        return System.Text.Json.Nodes.JsonNode.Parse(current.GetRawText())!;
    }

    [Theory]
    [InlineData("maxFilesChanged", 0, "gate.maxFilesChanged")]
    [InlineData("maxFilesChanged", 201, "gate.maxFilesChanged")]
    [InlineData("maxSourceLinesChanged", 9, "gate.maxSourceLinesChanged")]
    [InlineData("maxSourceLinesChanged", 5001, "gate.maxSourceLinesChanged")]
    [InlineData("maxFilesChanged", 2.5, "gate.maxFilesChanged")]
    [InlineData("maxSourceLinesChanged", 100.5, "gate.maxSourceLinesChanged")]
    public async Task Changed_gate_limits_out_of_range_or_not_whole_are_refused_naming_the_field(string property, double value, string field)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var draft = await LoadDraftAsync(ui);
        draft[property] = value;
        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(body.GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains(field, StringComparison.Ordinal));
        Assert.Equal(6, ConfigLoader.Load(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")).Gate.MaxFilesChanged);
        Assert.Empty(new SettingsChangeStore(ui.Workspace, "demo").List());
    }

    [Fact]
    public async Task Gate_limits_in_range_are_saved_the_rest_of_the_config_is_kept_and_each_change_is_recorded()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = ui.Workspace.ProjectFolder("demo");
        var before = ConfigLoader.Load(ui.RepoFolder, folder);
        var draft = await LoadDraftAsync(ui);
        draft["maxFilesChanged"] = 200;
        draft["maxSourceLinesChanged"] = 10;
        var sent = DateTimeOffset.UtcNow;
        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);
        Assert.True(status == HttpStatusCode.OK, body.ToString());

        var after = ConfigLoader.Load(ui.RepoFolder, folder);
        Assert.Equal((200, 10),(after.Gate.MaxFilesChanged, after.Gate.MaxSourceLinesChanged));
        var expected = before with { Gate = before.Gate with { MaxFilesChanged = 200, MaxSourceLinesChanged = 10 } };
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(after));

        var history = new SettingsChangeStore(ui.Workspace, "demo").List();
        Assert.Equal(2, history.Count);
        var files = Assert.Single(history, c => c.Field == "gate.maxFilesChanged");
        Assert.Equal(("6", "200"), (files.OldValue, files.NewValue));
        Assert.InRange(files.At, sent, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Changing_only_the_gate_preset_moves_the_limits_and_an_unknown_preset_is_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = ui.Workspace.ProjectFolder("demo");
        var draft = await LoadDraftAsync(ui);
        draft["gatePreset"] = "large";
        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        var saved = ConfigLoader.Load(ui.RepoFolder, folder);
        Assert.Equal("large", saved.Gate.Preset);
        Assert.Equal((15, 600), (saved.Gate.MaxFilesChanged, saved.Gate.MaxSourceLinesChanged));
        Assert.Null(saved.Gate.ConfiguredMaxFilesChanged);
        Assert.Null(saved.Gate.ConfiguredMaxSourceLinesChanged);

        draft = await LoadDraftAsync(ui);
        draft["gatePreset"] = "huge";
        (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("gate.preset", body.ToString());
        Assert.Equal("large", ConfigLoader.Load(ui.RepoFolder, folder).Gate.Preset);
    }

    [Fact]
    public async Task A_wizard_project_saves_only_the_preset_and_its_limits_name_it_as_the_source()
    {
        await using var ui = new UiFixture();
        var folder = ui.Workspace.ProjectFolder("demo");
        var (_, analyzed) = await ui.PostAsync("/api/wizard/analyze", new { folder = ui.RepoFolder });
        var wizard = System.Text.Json.Nodes.JsonNode.Parse(analyzed.GetProperty("draft").GetRawText())!;
        Assert.Equal("normal", wizard["gatePreset"]!.GetValue<string>());

        // The wizard posts the analyzed draft back, with what the person filled in.
        wizard["key"] = "demo";
        wizard["buildCommand"] = "dotnet build";
        wizard["testCommand"] = "dotnet test";
        wizard["writablePaths"] = new System.Text.Json.Nodes.JsonArray("src/**");
        var (status, body) = await ui.PostAsync("/api/projects", wizard);
        Assert.True(status == HttpStatusCode.Created, body.ToString());

        // Outside gate.presets the file holds no limit numbers.
        var file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(ConfigLoader.ConfigPath(ui.RepoFolder, folder)))!["gate"]!.AsObject();
        Assert.Equal("normal", file["preset"]!.GetValue<string>());
        Assert.False(file.ContainsKey("maxFilesChanged"));
        Assert.False(file.ContainsKey("maxSourceLinesChanged"));
        var gate = ConfigLoader.Load(ui.RepoFolder, folder).Gate;
        Assert.Null(gate.ConfiguredMaxFilesChanged);
        Assert.Null(gate.ConfiguredMaxSourceLinesChanged);
        var limits = Autopilot.Core.Gate.GateLimitResolver.Resolve(null, gate);
        Assert.Equal(("preset normal", "preset normal"), (limits.FilesSource, limits.SourceLinesSource));
    }

    [Fact]
    public async Task A_save_that_changes_no_limit_writes_no_history_and_an_untouched_out_of_range_limit_still_saves()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = ui.Workspace.ProjectFolder("demo");
        var config = ConfigLoader.Load(ui.RepoFolder, folder);
        ConfigLoader.Save(config with { Gate = config.Gate with { MaxFilesChanged = 500, MaxSourceLinesChanged = 9000 } }, ui.RepoFolder, folder);

        var draft = await LoadDraftAsync(ui);
        Assert.Equal(500, draft["maxFilesChanged"]!.GetValue<double>());
        draft["trust"] = "safe";
        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        var saved = ConfigLoader.Load(ui.RepoFolder, folder);
        Assert.Equal((500, 9000), (saved.Gate.MaxFilesChanged, saved.Gate.MaxSourceLinesChanged));
        Assert.Equal("safe", saved.Trust);
        Assert.Empty(new SettingsChangeStore(ui.Workspace, "demo").List());

        // Changing the out-of-range limit to another out-of-range value is a change, so it is refused.
        draft["maxFilesChanged"] = 501;
        var (refused, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);
        Assert.Equal(HttpStatusCode.BadRequest, refused);
    }

    [Fact]
    public void Settings_page_script_checks_the_same_ranges_only_for_changed_values_and_shows_default_current_and_warning()
    {
        var root = AppContext.BaseDirectory;
        var dir = new DirectoryInfo(root);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var js = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "js");
        var form = File.ReadAllText(Path.Combine(js, "setupform.js"));
        foreach (var expected in new[] { "min: 1, max: 200", "min: 10, max: 5000", "Number.isInteger", "value === original[l.path]", "Default ${l.def}", "Current value ${loaded}", "loosens this review check" })
        {
            Assert.Contains(expected, form, StringComparison.Ordinal);
        }

        Assert.Contains("gateLimitProblems(draft, original)", File.ReadAllText(Path.Combine(js, "settings.js")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Context_documents_are_read_and_written_only_inside_the_listed_paths()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var (_, current) = await ui.GetAsync("/api/projects/demo/setup");
        var draft = System.Text.Json.Nodes.JsonNode.Parse(current.GetRawText())!;
        draft["context"] = new System.Text.Json.Nodes.JsonArray("docs/rules.md");
        var (saved, savedBody) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);
        Assert.True(saved == HttpStatusCode.OK, savedBody.ToString());

        var (writeStatus, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/context/file", new { path = "docs/rules.md", text = "Use tabs." });
        Assert.Equal(HttpStatusCode.OK, writeStatus);
        var (_, file) = await ui.GetAsync("/api/projects/demo/context/file?path=docs%2Frules.md");
        Assert.Equal("Use tabs.", file.GetProperty("text").GetString());
        var (_, list) = await ui.GetAsync("/api/projects/demo/context");
        Assert.Equal("docs/rules.md", list[0].GetString());

        var (outside, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/context/file", new { path = "../secrets.txt", text = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, outside);
        var (unlisted, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/context/file", new { path = "src/Program.cs", text = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, unlisted);
    }

    [Fact]
    public async Task An_unknown_project_is_not_found()
    {
        await using var ui = new UiFixture();
        var (status, _) = await ui.GetAsync("/api/projects/ghost/tasks");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    private static string FolderWith(string name, params (string Path, string Content)[] files)
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-analyze-" + Guid.NewGuid().ToString("N")[..10], name);
        Directory.CreateDirectory(Path.Combine(folder, ".git")); // enough for the registry; git itself finds nothing
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return folder;
    }

    [Fact]
    public async Task Analyze_returns_a_complete_draft_with_the_evidence_for_each_value()
    {
        await using var ui = new UiFixture();
        var folder = FolderWith("Shop Api", ("Shop.sln", ""), ("src/Api/Api.csproj", "<Project/>"), ("tests/Api.Tests/Api.Tests.csproj", "<Project/>"), ("CLAUDE.md", "rules"));

        var (status, body) = await ui.PostAsync("/api/wizard/analyze", new { folder });

        Assert.Equal(HttpStatusCode.OK, status);
        var draft = body.GetProperty("draft");
        Assert.Equal("dotnet build \"Shop.sln\"", draft.GetProperty("buildCommand").GetString());
        Assert.Equal("shop-api", draft.GetProperty("key").GetString());
        Assert.Contains("src/**", draft.GetProperty("writablePaths").EnumerateArray().Select(p => p.GetString()));
        Assert.Empty(draft.GetProperty("context").EnumerateArray());
        var rules = body.GetProperty("analysis").GetProperty("context").EnumerateArray().Single(c => c.GetProperty("value").GetString() == "CLAUDE.md");
        Assert.Equal(5, rules.GetProperty("size").GetInt64());
        Assert.Equal("rules", rules.GetProperty("preview").GetString());
        Assert.Equal(AnalyzeResult.RepositoryInstructionsWarning, body.GetProperty("contextWarning").GetString());
        Assert.Equal("local", draft.GetProperty("taskSource").GetString());
        var build = body.GetProperty("analysis").GetProperty("build");
        Assert.Contains("Shop.sln", build.GetProperty("evidence").GetString());
        Assert.Equal("high", build.GetProperty("confidence").GetString()!.ToLowerInvariant());
        Assert.All(body.GetProperty("analysis").GetProperty("riskPaths").EnumerateArray(), r => Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("evidence").GetString())));
    }

    [Fact]
    public async Task The_analyzed_draft_can_be_created_without_further_edits()
    {
        await using var ui = new UiFixture();
        var folder = FolderWith("shop", ("Shop.sln", ""), ("src/Api/Api.csproj", "<Project/>"));
        var (_, analyzed) = await ui.PostAsync("/api/wizard/analyze", new { folder });

        var (checks, result) = await ui.PostAsync("/api/wizard/check", new { step = 6, draft = analyzed.GetProperty("draft") });
        Assert.Equal(HttpStatusCode.OK, checks);
        Assert.True(result.GetProperty("passed").GetBoolean());

        var (created, _) = await ui.PostAsync("/api/projects", analyzed.GetProperty("draft"));
        Assert.Equal(HttpStatusCode.Created, created);
        var config = ConfigLoader.Load(folder, ui.Workspace.ProjectFolder("shop"));
        Assert.Equal("dotnet build \"Shop.sln\"", config.Commands.Build);
        Assert.Contains("**/*.csproj", config.RiskPaths);
    }

    [Fact]
    public async Task Analyze_names_what_only_a_person_can_answer_and_refuses_a_missing_folder()
    {
        await using var ui = new UiFixture();
        var folder = FolderWith("notes", ("readme.txt", "hello"));

        var (_, body) = await ui.PostAsync("/api/wizard/analyze", new { folder });
        var needs = body.GetProperty("analysis").GetProperty("needsInput").EnumerateArray().Select(n => n.GetProperty("field").GetString()).ToList();
        Assert.Contains("buildCommand", needs);
        Assert.Contains("testCommand", needs);
        Assert.Contains("writablePaths", needs);

        var (status, error) = await ui.PostAsync("/api/wizard/analyze", new { folder = Path.Combine(Path.GetTempPath(), "autopilot-nope-" + Guid.NewGuid().ToString("N")) });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("does not exist", error.GetProperty("problems")[0].GetString());

        var (empty, _) = await ui.PostAsync("/api/wizard/analyze", new { folder = "" });
        Assert.Equal(HttpStatusCode.BadRequest, empty);
    }

    [Fact]
    public async Task Analyze_needs_a_session_like_every_other_endpoint()
    {
        await using var ui = new UiFixture(signedIn: false, requireKey: true);
        var (status, _) = await ui.PostAsync("/api/wizard/analyze", new { folder = ui.RepoFolder });
        Assert.NotEqual(HttpStatusCode.OK, status);
    }
}
