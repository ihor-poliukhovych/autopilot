using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

public sealed class ConfigLoaderTests
{
    [Fact]
    public void Parse_allows_comments_and_trailing_commas_and_keeps_defaults()
    {
        var config = ConfigLoader.Parse("""
            {
              // project settings
              "baseBranch": "develop",
              "commands": { "build": "make", },
              "writablePaths": ["app/**",],
            }
            """);

        Assert.Equal("develop", config.BaseBranch);
        Assert.Equal("make", config.Commands.Build);
        Assert.Equal("dotnet test", config.Commands.Test);
        Assert.Equal(["app/**"], config.WritablePaths);
        Assert.Equal(6, config.Gate.MaxFilesChanged);
        Assert.Equal("local", config.Modules.WorkItems.Type);
        Assert.Equal(["Read", "Grep", "Glob"], config.Roles.Triage.AllowedTools);
    }

    [Theory]
    [InlineData("logs", "triage", "*", "\"*\"")]
    [InlineData("logs", "triage", "", "\"\"")]
    [InlineData("logs", "build", "get_*", "\"get_*\"")]
    [InlineData("logs", "build", "a__b", "\"a__b\"")]
    [InlineData("lo__gs", "build", "get", "\"lo__gs\"")]
    [InlineData("bad name", "build", "get", "\"bad name\"")]
    [InlineData("logs", "deploy", "get", "\"deploy\"")]
    public void The_mcp_setting_is_refused_on_save_and_the_message_names_the_value(string server, string step, string tool, string named)
    {
        var config = new AutopilotConfig
        {
            Mcp = [new McpServerAccess { Server = server, Tools = new Dictionary<string, IReadOnlyList<string>> { [step] = [tool] } }],
        };

        var problem = Assert.Single(ConfigLoader.Validate(config));

        Assert.StartsWith("mcp", problem, StringComparison.Ordinal);
        Assert.Contains(named, problem, StringComparison.Ordinal);
        var good = new AutopilotConfig
        {
            Mcp = [new McpServerAccess { Server = "logs", Tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get_error_groups"] } }],
        };
        Assert.Empty(ConfigLoader.Validate(good));
    }

    [Theory]
    [InlineData("/etc/logo.png")]
    [InlineData("C:\\icons\\logo.png")]
    [InlineData("../logo.png")]
    [InlineData("icons/../../logo.png")]
    [InlineData("icons/logo.exe")]
    [InlineData("icons/logo")]
    public void An_mcp_icon_that_is_absolute_leaves_the_config_folder_or_is_not_an_image_is_refused_naming_the_value(string icon)
    {
        var config = new AutopilotConfig { Mcp = [new McpServerAccess { Server = "logs", Icon = icon }] };

        var problem = Assert.Single(ConfigLoader.Validate(config));

        Assert.Contains($"\"{icon}\"", problem, StringComparison.Ordinal);
        var ok = ConfigLoader.Parse("""{ "mcp": [ { "server": "logs", "title": "Logs", "icon": "icons/./logs.SVG" }, { "server": "db" } ] }""");
        Assert.Empty(ConfigLoader.Validate(ok));
        Assert.Equal(("Logs", "icons/./logs.SVG", null), (ok.Mcp![0].Title, ok.Mcp[0].Icon, ok.Mcp[1].Icon));
    }

    [Fact]
    public async Task The_remote_is_the_file_then_the_module_then_the_tracked_remote_then_origin_and_only_a_chosen_one_is_saved()
    {
        using var repo = await TestRepo.CreateAsync();
        await repo.GitAsync("config", "branch.main.remote", "upstream");
        ConfigLoader.Save(new AutopilotConfig(), repo.Root);
        var path = ConfigLoader.ConfigPath(repo.Root);

        // Nobody chose a remote: the tracked one is used, and a save does not write it (nor origin).
        var loaded = ConfigLoader.Load(repo.Root);
        Assert.Equal("upstream", loaded.Remote);
        ConfigLoader.Save(loaded, repo.Root);
        Assert.DoesNotContain("\"remote\"", File.ReadAllText(path), StringComparison.Ordinal);

        // A module remote wins over the tracked one; the file's remote wins over both and is written back unchanged.
        var module = ConfigLoader.Parse("""{ "modules": { "workItems": { "type": "azure-devops", "settings": { "remote": "ado" } } } }""");
        Assert.Equal("ado", module.Remote);
        var chosen = ConfigLoader.Parse("""{ "remote": "upstream", "modules": { "workItems": { "type": "azure-devops", "settings": { "remote": "ado" } } } }""");
        Assert.Equal("upstream", chosen.Remote);
        Assert.Contains("\"remote\": \"upstream\"", ConfigLoader.Serialize(chosen), StringComparison.Ordinal);

        // No remote anywhere: origin.
        Assert.Equal("origin", ConfigLoader.Parse("{}").Remote);
    }

    [Fact]
    public void Generated_paths_default_to_ef_migrations_a_project_value_replaces_them_and_an_empty_entry_is_reported()
    {
        Assert.Equal(["**/Migrations/*.Designer.cs", "**/Migrations/*ModelSnapshot.cs"], ConfigLoader.Parse("{}").Gate.GeneratedPaths);
        Assert.Equal(["gen/**"], ConfigLoader.Parse("""{ "gate": { "generatedPaths": ["gen/**"] } }""").Gate.GeneratedPaths);

        var bad = ConfigLoader.Parse("""{ "writablePaths": ["src/**"], "gate": { "generatedPaths": [""] } }""");
        Assert.Contains(ConfigLoader.Validate(bad), p => p.StartsWith("gate.generatedPaths has an empty entry", StringComparison.Ordinal));
    }

    [Fact]
    public void Gate_defaults_are_unchanged_and_no_preset_is_chosen()
    {
        var gate = ConfigLoader.Parse("{}").Gate;

        Assert.Equal(6, gate.MaxFilesChanged);
        Assert.Equal(150, gate.MaxSourceLinesChanged);
        Assert.Null(gate.Preset);
        Assert.Equal(["small", "normal", "large"], gate.Presets.Keys.ToArray());
        Assert.Equal(6, gate.Presets["normal"].MaxFilesChanged);
        Assert.Equal(150, gate.Presets["normal"].MaxSourceLinesChanged);
        Assert.Empty(ConfigLoader.Validate(ConfigLoader.Parse("""{ "writablePaths": ["src/**"] }""")));
    }

    [Fact]
    public void Changing_only_the_preset_changes_the_limits()
    {
        var small = ConfigLoader.Parse("""{ "gate": { "preset": "small" } }""").Gate;
        var large = ConfigLoader.Parse("""{ "gate": { "preset": "Large" } }""").Gate;

        Assert.Equal((3, 80), (small.MaxFilesChanged, small.MaxSourceLinesChanged));
        Assert.Equal((15, 600), (large.MaxFilesChanged, large.MaxSourceLinesChanged));
    }

    [Fact]
    public void Unset_limits_are_not_written_to_the_file()
    {
        var json = ConfigLoader.Serialize(ConfigLoader.Parse("""{ "gate": { "preset": "large", "maxFilesChanged": 15 } }"""));
        var gate = System.Text.Json.Nodes.JsonNode.Parse(json)!["gate"]!.AsObject();

        Assert.False(gate.ContainsKey("maxFilesChanged"));
        Assert.False(gate.ContainsKey("maxSourceLinesChanged"));
    }

    [Fact]
    public void Explicit_gate_values_win_over_the_preset()
    {
        var gate = ConfigLoader.Parse("""{ "gate": { "preset": "large", "maxFilesChanged": 9 } }""").Gate;

        Assert.Equal(9, gate.MaxFilesChanged);
        Assert.Equal(600, gate.MaxSourceLinesChanged);
    }

    [Fact]
    public void A_file_can_add_its_own_preset()
    {
        var gate = ConfigLoader.Parse("""
            { "gate": { "preset": "huge", "presets": { "huge": { "maxFilesChanged": 50, "maxSourceLinesChanged": 3000 } } } }
            """).Gate;

        Assert.Equal(50, gate.MaxFilesChanged);
        Assert.Equal(3000, gate.MaxSourceLinesChanged);
        Assert.Contains("small", gate.Presets.Keys);
    }

    [Fact]
    public void Unknown_preset_name_keeps_the_defaults_and_is_reported()
    {
        var config = ConfigLoader.Parse("""{ "writablePaths": ["src/**"], "gate": { "preset": "giant" } }""");

        Assert.Equal(6, config.Gate.MaxFilesChanged);
        Assert.Equal(150, config.Gate.MaxSourceLinesChanged);
        var problem = Assert.Single(ConfigLoader.Validate(config));
        Assert.Contains("gate.preset is \"giant\"", problem);
        Assert.Contains("small, normal, large", problem);
    }

    [Fact]
    public void Non_positive_preset_limits_are_reported()
    {
        var config = ConfigLoader.Parse("""{ "writablePaths": ["src/**"], "gate": { "presets": { "small": { "maxFilesChanged": 0 } } } }""");

        Assert.Contains(ConfigLoader.Validate(config), p => p.Contains("gate.presets.small.maxFilesChanged"));
    }

    [Fact]
    public void Parse_reports_bad_json_in_plain_words()
    {
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Parse("{ \"baseBranch\": ", "x.json"));
        Assert.Contains("x.json is not valid JSON", ex.Message);
    }

    [Fact]
    public void LoadFile_missing_file_says_to_run_init()
    {
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.LoadFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "autopilot.json")));
        Assert.Contains("autopilot init", ex.Message);
    }

    [Fact]
    public void Save_then_load_round_trips()
    {
        using var temp = new TempFolder();
        var config = new AutopilotConfig
        {
            BaseBranch = "trunk",
            WritablePaths = ["src/**"],
            Gate = new GateConfig { MaxFilesChanged = 3 },
            Modules = new ModulesConfig { Diagnostics = new ModuleConfig { Type = "jsonl", Settings = new Dictionary<string, string> { ["Path"] = "log.jsonl" } } },
        };

        ConfigLoader.Save(config, temp.Path);
        var text = File.ReadAllText(ConfigLoader.ConfigPath(temp.Path));
        var loaded = ConfigLoader.Load(temp.Path);

        Assert.Contains("\"baseBranch\": \"trunk\"", text);
        Assert.Contains("\"Path\"", text); // module setting keys are kept as written
        Assert.Equal("trunk", loaded.BaseBranch);
        Assert.Equal(3, loaded.Gate.MaxFilesChanged);
        Assert.Equal("log.jsonl", loaded.Modules.Diagnostics.Settings["Path"]);
        Assert.Empty(ConfigLoader.Validate(loaded));
    }

    [Fact]
    public void Defaults_are_valid()
    {
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig()));
    }

    [Fact]
    public void Validate_lists_every_problem()
    {
        var config = ConfigLoader.Parse("""
            {
              "commands": { "build": "", "test": " " },
              "writablePaths": [],
              "gate": { "maxFilesChanged": 0, "maxSourceLinesChanged": -1 },
              "roles": { "reviewer": { "maxToolCalls": 0, "allowedTools": ["Read"] } },
              "modules": {
                "workItems": { "type": "jira" },
                "publisher": { "type": "azure-devops" },
                "diagnostics": { "type": "none" }
              }
            }
            """);

        var problems = ConfigLoader.Validate(config);

        Assert.Contains(problems, p => p.StartsWith("commands.build is empty", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("commands.test is empty", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("writablePaths is empty", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("gate.maxFilesChanged is 0", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("gate.maxSourceLinesChanged is -1", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("roles.reviewer.maxToolCalls is 0", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("\"jira\" is unknown", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("not available", StringComparison.Ordinal));
        Assert.Equal(7, problems.Count);
    }

    [Theory]
    [InlineData(".autopilot/**")]
    [InlineData("./.autopilot/autopilot.json")]
    [InlineData(".autopilot")]
    [InlineData("**/.autopilot/**")]
    [InlineData(".*/**")]
    public void Validate_rejects_writable_paths_into_autopilot_folder(string pattern)
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { WritablePaths = ["src/**", pattern] });
        var problem = Assert.Single(problems);
        Assert.Contains("points into .autopilot/", problem);
    }

    [Theory]
    [InlineData("**")]
    [InlineData("src/**")]
    [InlineData("autopilot/**")]
    public void Validate_allows_other_writable_paths(string pattern)
    {
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig { WritablePaths = [pattern] }));
    }

    [Fact]
    public void Partial_role_keeps_the_role_defaults()
    {
        var config = ConfigLoader.Parse("""
            {
              "roles": {
                "triage": { "model": "haiku" },
                "Implementer": { "maxToolCalls": 5 }
              },
              "gate": { "maxFilesChanged": 3 },
              "modules": { "publisher": { "settings": { "x": "y" } } }
            }
            """);

        Assert.Equal("haiku", config.Roles.Triage.Model);
        Assert.Equal(RoleConfig.TriageDefault.AllowedTools, config.Roles.Triage.AllowedTools);
        Assert.Equal(RoleConfig.TriageDefault.MaxToolCalls, config.Roles.Triage.MaxToolCalls);
        Assert.Equal(5, config.Roles.Implementer.MaxToolCalls);
        Assert.Equal(RoleConfig.ImplementerDefault.AllowedCommands, config.Roles.Implementer.AllowedCommands);
        Assert.Equal(RoleConfig.ReviewerDefault.AllowedTools, config.Roles.Reviewer.AllowedTools);
        Assert.Equal(3, config.Gate.MaxFilesChanged);
        Assert.Equal(150, config.Gate.MaxSourceLinesChanged);
        Assert.Equal("local", config.Modules.Publisher.Type);
        Assert.Equal("y", config.Modules.Publisher.Settings["x"]);
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public void Arrays_in_the_file_replace_the_defaults()
    {
        var config = ConfigLoader.Parse("""{ "roles": { "reviewer": { "allowedTools": ["Read"] } }, "riskPaths": ["x/**"] }""");

        Assert.Equal(["Read"], config.Roles.Reviewer.AllowedTools);
        Assert.Equal(["x/**"], config.RiskPaths);
    }

    [Fact]
    public void Null_section_is_still_reported_as_missing()
    {
        var config = ConfigLoader.Parse("""{ "roles": null }""");

        Assert.Contains(ConfigLoader.Validate(config), p => p.StartsWith("roles is missing", StringComparison.Ordinal));
    }

    [Fact]
    public void A_file_that_is_not_an_object_is_refused()
    {
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Parse("[1, 2]", "x.json"));
        Assert.Contains("JSON object", ex.Message);
    }

    [Fact]
    public void Save_writes_only_set_values_and_keeps_keys_the_file_holds()
    {
        using var temp = new TempFolder();
        var config = new AutopilotConfig { BaseBranch = "trunk" };
        config = config with { Spec = config.Spec with { UiPaths = [.. config.Spec.UiPaths.Where(p => !p.StartsWith("src/Autopilot.", StringComparison.Ordinal))] } };

        ConfigLoader.Save(config, temp.Path);
        var text = File.ReadAllText(ConfigLoader.ConfigPath(temp.Path));

        Assert.Contains("\"baseBranch\": \"trunk\"", text);
        Assert.DoesNotContain("uiWords", text);
        Assert.DoesNotContain("triage", text);
        Assert.DoesNotContain("maxFilesChanged", text);
        Assert.Equal(ConfigLoader.Serialize(config), ConfigLoader.Serialize(ConfigLoader.Load(temp.Path)));

        // A key the file holds stays, even when its value equals the default.
        File.WriteAllText(ConfigLoader.ConfigPath(temp.Path), """{ "spec": { "uiWords": ["ui", "design", "page", "banner", "dialog", "wizard", "form", "screen"] } }""");
        ConfigLoader.Save(ConfigLoader.Load(temp.Path) with { BaseBranch = "dev" }, temp.Path);
        text = File.ReadAllText(ConfigLoader.ConfigPath(temp.Path));
        Assert.Contains("uiWords", text);
        Assert.Contains("\"baseBranch\": \"dev\"", text);
    }

    [Fact]
    public void Save_never_writes_autopilots_own_ui_paths_into_another_project()
    {
        using var temp = new TempFolder();
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigLoader.ConfigPath(temp.Path))!);
        File.WriteAllText(ConfigLoader.ConfigPath(temp.Path), """{ "spec": { "uiPaths": ["src/Autopilot.Web/wwwroot/**", "web/**"] } }""");

        ConfigLoader.Save(ConfigLoader.Load(temp.Path), temp.Path);
        var text = File.ReadAllText(ConfigLoader.ConfigPath(temp.Path));
        Assert.DoesNotContain("Autopilot.Web", text);
        Assert.Equal(["web/**"], ConfigLoader.Load(temp.Path).Spec.UiPaths);

        // A new project holding the built-in default gets no Autopilot folder either.
        using var fresh = new TempFolder();
        ConfigLoader.Save(new AutopilotConfig(), fresh.Path);
        Assert.DoesNotContain("Autopilot.Web", File.ReadAllText(ConfigLoader.ConfigPath(fresh.Path)));
        Assert.DoesNotContain("src/Autopilot.", string.Join(",", ConfigLoader.Load(fresh.Path).Spec.UiPaths));
    }

    [Fact]
    public void Saved_file_keeps_quotes_and_plus_readable()
    {
        using var temp = new TempFolder();
        ConfigLoader.Save(new AutopilotConfig { Commands = new CommandsConfig { Build = "make \"all\" C++" } }, temp.Path);

        var text = File.ReadAllText(ConfigLoader.ConfigPath(temp.Path));

        Assert.Contains("C++", text);
        Assert.Contains("\\\"all\\\"", text);
        Assert.DoesNotContain(@"\u0022", text);
        Assert.DoesNotContain(@"\u002B", text);
        Assert.Equal("make \"all\" C++", ConfigLoader.Load(temp.Path).Commands.Build);
    }

    [Fact]
    public void Default_risk_paths_cover_props_and_targets()
    {
        Assert.Contains("**/*.props", new AutopilotConfig().RiskPaths);
        Assert.Contains("**/*.targets", new AutopilotConfig().RiskPaths);
    }

    [Theory]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("anthropic_base_url")]
    [InlineData("AUTOPILOT_ADO_PAT")]
    public void Pass_environment_refuses_anthropic_and_autopilot_names(string name)
    {
        var config = new AutopilotConfig { PassEnvironment = ["JAVA_HOME", name] };

        var problem = Assert.Single(ConfigLoader.Validate(config));
        Assert.Contains(name, problem);
        Assert.Contains("never passed", problem);
    }

    [Fact]
    public void Pass_environment_defaults_to_empty_and_reads_from_the_file()
    {
        Assert.Empty(new AutopilotConfig().PassEnvironment);
        Assert.Equal(["JAVA_HOME"], ConfigLoader.Parse("""{ "passEnvironment": ["JAVA_HOME"] }""").PassEnvironment);
    }
}
