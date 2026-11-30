using Autopilot.Core.Config;
using Autopilot.Core.Models;

namespace Autopilot.Core.Tests.Models;

public sealed class ModelResolverTests
{
    private static readonly string[] None = [];

    private static AutopilotConfig Config(string? model = null, string? effort = null, string? poolModel = null, string? poolEffort = null) =>
        new() { Model = model, Effort = effort, Pool = new PoolConfig { Model = poolModel, Effort = poolEffort } };

    [Fact]
    public void Defaults_come_from_the_embedded_file_for_all_four_roles()
    {
        var all = ModelResolver.ResolveAll(new AutopilotConfig());
        Assert.Equal([ModelRole.Triage, ModelRole.Implementer, ModelRole.Reviewer, ModelRole.Master], all.Select(r => r.Role));
        Assert.All(all, r =>
        {
            Assert.Equal(SettingSource.Default, r.ModelSource);
            Assert.Equal(SettingSource.Default, r.EffortSource);
            Assert.True(KnownModels.Default.IsKnown(r.Model));
            Assert.True(EffortLevels.IsValid(r.Effort));
            Assert.Empty(r.Problems);
        });
    }

    [Fact]
    public void Project_beats_default()
    {
        var r = ModelResolver.Resolve(Config(model: "opus", effort: "high"), ModelRole.Implementer);
        Assert.Equal(("opus", SettingSource.Project, "high", SettingSource.Project), (r.Model, r.ModelSource, r.Effort, r.EffortSource));
    }

    [Fact]
    public void Pool_beats_project()
    {
        var r = ModelResolver.Resolve(Config("opus", "high", "haiku", "low"), ModelRole.Reviewer);
        Assert.Equal(("haiku", SettingSource.Pool, "low", SettingSource.Pool), (r.Model, r.ModelSource, r.Effort, r.EffortSource));
    }

    [Fact]
    public void Cli_flags_beat_task_labels_pool_and_project()
    {
        var cli = new CliModelSelection("haiku", "low");
        var r = ModelResolver.Resolve(Config("opus", "high", "sonnet", "medium"), ModelRole.Implementer, ["model:sonnet", "effort:high"], cli: cli);
        Assert.Equal(("haiku", SettingSource.Cli, "low", SettingSource.Cli), (r.Model, r.ModelSource, r.Effort, r.EffortSource));
        Assert.Empty(r.Problems);
    }

    [Fact]
    public void Cli_flag_for_one_setting_leaves_the_other_to_the_task_label()
    {
        var r = ModelResolver.Resolve(Config(), ModelRole.Implementer, ["model:sonnet", "effort:high"], cli: new CliModelSelection(null, "low"));
        Assert.Equal(("sonnet", SettingSource.Task, "low", SettingSource.Cli), (r.Model, r.ModelSource, r.Effort, r.EffortSource));
    }

    [Fact]
    public void Cli_source_is_named_cli()
    {
        Assert.Equal("cli", ModelResolver.SourceName(SettingSource.Cli));
        Assert.Equal(["task", "pool", "project", "default"],
            new[] { SettingSource.Task, SettingSource.Pool, SettingSource.Project, SettingSource.Default }.Select(ModelResolver.SourceName));
    }

    [Fact]
    public void Parse_accepts_valid_values_trimmed_and_lower_case_effort()
    {
        var parsed = CliModelSelection.Parse(" opus ", " HIGH ");
        Assert.Equal(new CliModelSelection("opus", "high"), parsed);
        Assert.Equal(CliModelSelection.None, CliModelSelection.Parse(null, null));
    }

    [Fact]
    public void Parse_rejects_an_unknown_model_and_lists_the_valid_ones()
    {
        var ex = Assert.Throws<ArgumentException>(() => CliModelSelection.Parse("gpt-9", null));
        Assert.Contains("--model", ex.Message);
        foreach (var id in KnownModels.Default.Ids)
        {
            Assert.Contains(id, ex.Message);
        }
    }

    [Fact]
    public void Parse_rejects_an_invalid_effort_and_lists_the_valid_ones()
    {
        var ex = Assert.Throws<ArgumentException>(() => CliModelSelection.Parse(null, "extreme"));
        Assert.Contains("--effort", ex.Message);
        foreach (var level in EffortLevels.All)
        {
            Assert.Contains(level, ex.Message);
        }
    }

    [Fact]
    public void Task_labels_beat_pool()
    {
        var r = ModelResolver.Resolve(Config("opus", "high", "haiku", "low"), ModelRole.Triage, ["model:sonnet", "effort:medium"]);
        Assert.Equal(("sonnet", SettingSource.Task, "medium", SettingSource.Task), (r.Model, r.ModelSource, r.Effort, r.EffortSource));
    }

    [Fact]
    public void Absent_levels_fall_through_separately_for_model_and_effort()
    {
        // Task sets only the model, pool only the effort, project nothing for either.
        var r = ModelResolver.Resolve(Config(poolEffort: "high"), ModelRole.Implementer, ["model:opus"]);
        Assert.Equal(("opus", SettingSource.Task, "high", SettingSource.Pool), (r.Model, r.ModelSource, r.Effort, r.EffortSource));

        var p = ModelResolver.Resolve(Config(model: "haiku"), ModelRole.Implementer, ["effort:low"]);
        Assert.Equal(("haiku", SettingSource.Project, "low", SettingSource.Task), (p.Model, p.ModelSource, p.Effort, p.EffortSource));
    }

    [Fact]
    public void Master_uses_the_pool_master_model_before_the_pool_model()
    {
        var config = new AutopilotConfig { Pool = new PoolConfig { Model = "haiku", Master = new PoolMasterConfig { Model = "opus" } } };
        Assert.Equal("opus", ModelResolver.Resolve(config, ModelRole.Master).Model);
        Assert.Equal("haiku", ModelResolver.Resolve(config, ModelRole.Implementer).Model);
    }

    [Fact]
    public void Role_model_of_the_project_beats_the_project_wide_model()
    {
        var config = new AutopilotConfig { Model = "haiku", Roles = new RolesConfig { Reviewer = new RoleConfig { Model = "opus" } } };
        Assert.Equal("opus", ModelResolver.Resolve(config, ModelRole.Reviewer).Model);
        Assert.Equal("haiku", ModelResolver.Resolve(config, ModelRole.Triage).Model);
        Assert.Equal(SettingSource.Project, ModelResolver.Resolve(config, ModelRole.Reviewer).ModelSource);
    }

    [Fact]
    public void Unknown_pool_model_is_skipped_and_reported()
    {
        var r = ModelResolver.Resolve(Config(model: "opus", poolModel: "gpt-9"), ModelRole.Implementer);
        Assert.Equal(("opus", SettingSource.Project), (r.Model, r.ModelSource));
        var problem = Assert.Single(r.Problems);
        Assert.Contains("pool model \"gpt-9\"", problem);
    }

    [Fact]
    public void Invalid_project_effort_is_skipped_and_reported()
    {
        var r = ModelResolver.Resolve(Config(effort: "extreme"), ModelRole.Implementer);
        Assert.Equal(SettingSource.Default, r.EffortSource);
        Assert.Contains("project effort \"extreme\"", Assert.Single(r.Problems));
    }

    [Fact]
    public void Invalid_task_labels_are_reported_and_fall_through()
    {
        var r = ModelResolver.Resolve(Config(model: "opus", effort: "low"), ModelRole.Implementer, ["model:nope", "effort:ultra"]);
        Assert.Equal(("opus", SettingSource.Project, "low", SettingSource.Project), (r.Model, r.ModelSource, r.Effort, r.EffortSource));
        Assert.Equal(2, r.Problems.Count);
        Assert.Contains(r.Problems, p => p.Contains("unknown model \"nope\"", StringComparison.Ordinal));
        Assert.Contains(r.Problems, p => p.Contains("invalid effort \"ultra\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Config_validation_rejects_unknown_model_and_invalid_effort()
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { Model = "nope", Pool = new PoolConfig { Effort = "max" } });
        Assert.Contains(problems, p => p.StartsWith("model is \"nope\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("pool.effort is \"max\"", StringComparison.Ordinal));
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig { Model = "opus", Effort = "high" }));
    }

    [Fact]
    public void Settings_are_read_from_the_config_file()
    {
        var config = ConfigLoader.Parse("""{ "model": "opus", "effort": "high", "pool": { "model": "haiku" } }""");
        var r = ModelResolver.Resolve(config, ModelRole.Implementer);
        Assert.Equal(("haiku", SettingSource.Pool, "high", SettingSource.Project), (r.Model, r.ModelSource, r.Effort, r.EffortSource));
    }
}

public sealed class TaskOverridesTests
{
    [Fact]
    public void Labels_are_parsed_ignoring_case_and_other_labels()
    {
        var o = TaskOverrides.FromLabels(["bug", "Model:Opus", "EFFORT:High"], KnownModels.Default);
        Assert.Equal(("Opus", "high"), (o.Model, o.Effort));
        Assert.Empty(o.Problems);
    }

    [Fact]
    public void No_labels_give_no_overrides()
    {
        var o = TaskOverrides.FromLabels(null, KnownModels.Default);
        Assert.Null(o.Model);
        Assert.Null(o.Effort);
    }

    [Fact]
    public void First_valid_label_wins_and_a_second_is_reported()
    {
        var o = TaskOverrides.FromLabels(["model:opus", "model:haiku", "effort:low", "effort:high"], KnownModels.Default);
        Assert.Equal(("opus", "low"), (o.Model, o.Effort));
        Assert.Equal(2, o.Problems.Count);
    }

    [Fact]
    public void Empty_values_are_rejected()
    {
        var o = TaskOverrides.FromLabels(["model:", "effort:"], KnownModels.Default);
        Assert.Null(o.Model);
        Assert.Null(o.Effort);
        Assert.Equal(2, o.Problems.Count);
    }
}

public sealed class KnownModelsTests
{
    [Fact]
    public void Embedded_list_loads_and_knows_its_models()
    {
        Assert.True(KnownModels.Default.IsKnown("claude-opus-5-5"));
        Assert.True(KnownModels.Default.IsKnown("CLAUDE-OPUS-5-5"));
        Assert.False(KnownModels.Default.IsKnown("nope"));
        Assert.False(KnownModels.Default.IsKnown(null));
    }

    [Fact]
    public void Parse_rejects_a_default_that_is_not_in_the_list()
    {
        const string Json = """
            { "models": [ { "id": "a" } ],
              "defaults": { "triage": { "model": "b", "effort": "low" }, "implementer": { "model": "a", "effort": "low" },
                            "reviewer": { "model": "a", "effort": "low" }, "master": { "model": "a", "effort": "low" } } }
            """;
        var ex = Assert.Throws<InvalidOperationException>(() => KnownModels.Parse(Json));
        Assert.Contains("triage", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_rejects_an_invalid_default_effort()
    {
        const string Json = """
            { "models": [ { "id": "a" } ],
              "defaults": { "triage": { "model": "a", "effort": "max" }, "implementer": { "model": "a", "effort": "low" },
                            "reviewer": { "model": "a", "effort": "low" }, "master": { "model": "a", "effort": "low" } } }
            """;
        Assert.Throws<InvalidOperationException>(() => KnownModels.Parse(Json));
    }
}
