using Autopilot.Core.Config;
using Autopilot.Core.Models;

namespace Autopilot.Web.Tests;

/// <summary>The Models section of the project Settings page: round trip, save-time check and the model on the task page (#528).</summary>
public sealed class ModelSettingsTests
{
    private static AutopilotConfig ConfigWithModels() => new()
    {
        Roles = new RolesConfig
        {
            Triage = RoleConfig.TriageDefault with { Model = "claude-haiku-5-5", MaxToolCalls = 11 },
            Implementer = RoleConfig.ImplementerDefault with { Model = "claude-opus-5-5", MaxToolCalls = 77 },
            Reviewer = RoleConfig.ReviewerDefault with { Model = "my-proxy_model.v2", MaxToolCalls = 33 },
        },
        Pool = new PoolConfig
        {
            Concurrency = 3,
            Master = new PoolMasterConfig { Model = "claude-sonnet-5-5", MaxDecisionsPerRun = 42, Enabled = false },
        },
    };

    [Fact]
    public void The_four_models_round_trip_through_the_draft_and_keep_the_other_settings()
    {
        var config = ConfigWithModels();

        var draft = ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "local");
        Assert.Equal("claude-haiku-5-5", draft.Triage.Model);
        Assert.Equal("claude-opus-5-5", draft.Implementer.Model);
        Assert.Equal("my-proxy_model.v2", draft.Reviewer.Model);
        Assert.Equal("claude-sonnet-5-5", draft.MasterModel);

        var saved = draft.ApplyTo(config);

        Assert.Equal("claude-haiku-5-5", saved.Roles.Triage.Model);
        Assert.Equal("claude-opus-5-5", saved.Roles.Implementer.Model);
        Assert.Equal("my-proxy_model.v2", saved.Roles.Reviewer.Model);
        Assert.Equal("claude-sonnet-5-5", saved.Pool!.Master!.Model);
        Assert.Equal(11, saved.Roles.Triage.MaxToolCalls);
        Assert.Equal(77, saved.Roles.Implementer.MaxToolCalls);
        Assert.Equal(33, saved.Roles.Reviewer.MaxToolCalls);
        Assert.Equal(3, saved.Pool.Concurrency);
        Assert.Equal(42, saved.Pool.Master.MaxDecisionsPerRun);
        Assert.False(saved.Pool.Master.Enabled);
        Assert.Equal(config.Pool.Master.StayHuman, saved.Pool.Master.StayHuman);
    }

    private static readonly Dictionary<string, string> Connection = new()
    {
        ["organizationUrl"] = "https://dev.azure.com/o", ["project"] = "P", ["repository"] = "R", ["auth"] = "pat",
        ["tokenVariable"] = "AUTOPILOT_ADO_PAT", ["tenantVariable"] = "AUTOPILOT_ADO_TENANT_ID",
        ["clientIdVariable"] = "AUTOPILOT_ADO_CLIENT_ID", ["clientSecretVariable"] = "AUTOPILOT_ADO_CLIENT_SECRET",
    };

    private static AutopilotConfig Saved(string publisher) => new()
    {
        Identity = new IdentityConfig { Name = "Bot", Email = "bot@example.com" },
        Pool = new PoolConfig { Concurrency = 3, Master = new PoolMasterConfig { Model = "claude-sonnet-5-5" } },
        Commands = new CommandsConfig { Setup = "npm ci", Build = "npx nx build", Test = "npx nx test", FullTestsInGateOnly = true },
        Roles = new RolesConfig
        {
            RedTest = RoleConfig.RedTestDefault with { Model = "claude-haiku-5-5", MaxToolCalls = 9, AllowedCommands = ["npm ci", "npx jest"] },
            Spec = RoleConfig.SpecDefault with { MaxToolCalls = 5 },
        },
        Modules = new ModulesConfig
        {
            WorkItems = new ModuleConfig { Type = "azure-devops", Settings = new Dictionary<string, string>(Connection) { ["remote"] = "origin" } },
            Publisher = publisher == "local"
                ? new ModuleConfig { Type = "local" }
                : new ModuleConfig { Type = publisher, Settings = new Dictionary<string, string>(Connection) { ["tagPrefix"] = "x" } },
        },
    };

    [Fact]
    public void Saving_the_unchanged_form_returns_the_saved_config_and_keeps_commands_roles_and_publisher()
    {
        var config = Saved("local");
        var draft = ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "azure-devops");
        var back = draft.ApplyTo(config);

        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(config), System.Text.Json.JsonSerializer.Serialize(back));
        Assert.Equal("npm ci", back.Commands.Setup);
        Assert.Equal(["npm ci", "npx jest"], back.Roles.RedTest.AllowedCommands);
        Assert.Equal(9, back.Roles.RedTest.MaxToolCalls);
        Assert.Equal("local", back.Modules.Publisher.Type);
    }

    [Fact]
    public void The_task_source_never_changes_the_saved_publisher()
    {
        var local = Saved("local");
        var draft = ProjectDraft.FromConfig(local, "web", "Web", "C:/code/web", "azure-devops");
        var toLocal = (draft with { TaskSource = "local" }).ApplyTo(local);
        Assert.Equal("local", toLocal.Modules.Publisher.Type);
        Assert.Equal("local", (draft with { TaskSource = "azure-devops" }).ApplyTo(toLocal).Modules.Publisher.Type);

        var remote = Saved("azure-devops");
        var kept = (ProjectDraft.FromConfig(remote, "web", "Web", "C:/code/web", "azure-devops") with { TaskSource = "local" }).ApplyTo(remote);
        Assert.Equal("azure-devops", kept.Modules.Publisher.Type);
        Assert.Equal("x", kept.Modules.Publisher.Settings["tagPrefix"]);
    }

    [Fact]
    public void A_publisher_change_needs_an_explicit_value_and_a_connection_and_unknown_values_are_refused()
    {
        var local = Saved("local") with { Modules = new ModulesConfig() };
        var draft = ProjectDraft.FromConfig(local, "web", "Web", "C:/code/web", "local") with { Publisher = "azure-devops" };
        Assert.Equal("Connect Azure DevOps first: pushing drafts there needs the organization, project and repository.", draft.PublisherProblem(local));

        var withSource = draft with { TaskSource = "azure-devops", Ado = new AdoDraft { OrganizationUrl = "https://dev.azure.com/o", Project = "P", Repository = "R" } };
        Assert.Null(withSource.PublisherProblem(local));
        var applied = withSource.ApplyTo(local);
        Assert.Equal("azure-devops", applied.Modules.Publisher.Type);
        Assert.Equal("R", applied.Modules.Publisher.Settings["repository"]);

        var unknown = (draft with { Publisher = "ftp" }).PublisherProblem(local);
        Assert.Contains("local", unknown);
        Assert.Contains("azure-devops", unknown);
        Assert.Contains("github", unknown);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Default_or_an_empty_value_is_stored_as_null(string? value)
    {
        var config = ConfigWithModels();
        var draft = ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "local");

        var saved = (draft with
        {
            Triage = draft.Triage with { Model = value },
            Implementer = draft.Implementer with { Model = value },
            Reviewer = draft.Reviewer with { Model = value },
            MasterModel = value,
        }).ApplyTo(config);

        Assert.Null(saved.Roles.Triage.Model);
        Assert.Null(saved.Roles.Implementer.Model);
        Assert.Null(saved.Roles.Reviewer.Model);
        Assert.Null(saved.Pool!.Master!.Model);
        Assert.Equal(42, saved.Pool.Master.MaxDecisionsPerRun);
    }

    [Fact]
    public void The_defaults_stay_null()
    {
        var config = new AutopilotConfig();
        Assert.Null(config.Roles.Triage.Model);
        Assert.Null(config.Roles.Implementer.Model);
        Assert.Null(config.Roles.Reviewer.Model);
        Assert.Null((config.Pool ?? new PoolConfig()).Master?.Model);
        Assert.Empty(SetupService.ModelProblems(config));
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("bad/slash")]
    [InlineData("semi;colon")]
    public void An_invalid_id_is_rejected_with_its_key_named(string bad)
    {
        var config = ConfigWithModels();
        var draft = ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "local");

        var problems = SetupService.ModelProblems((draft with { Reviewer = draft.Reviewer with { Model = bad } }).ApplyTo(config));

        var problem = Assert.Single(problems);
        Assert.Contains("roles.reviewer.model", problem, StringComparison.Ordinal);
        Assert.Contains("100", problem, StringComparison.Ordinal);
        Assert.Contains("Default", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void An_invalid_pool_master_id_names_its_key()
    {
        var config = ConfigWithModels();
        var draft = ProjectDraft.FromConfig(config, "web", "Web", "C:/code/web", "local") with { MasterModel = "no good" };

        var problem = Assert.Single(SetupService.ModelProblems(draft.ApplyTo(config)));

        Assert.StartsWith("pool.master.model", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_too_long_id_is_rejected()
    {
        Assert.True(ModelIds.IsValid(new string('a', ModelIds.MaxLength)));
        Assert.False(ModelIds.IsValid(new string('a', ModelIds.MaxLength + 1)));
        Assert.Contains("roles.triage.model", ModelIds.Problem("roles.triage.model", new string('a', 101)), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_known_id_is_accepted()
    {
        Assert.NotEmpty(KnownModels.Default.Ids);
        foreach (var id in KnownModels.Default.Ids)
        {
            Assert.Null(ModelIds.Problem("roles.implementer.model", id));
        }
    }

    [Theory]
    [InlineData("my-proxy_model.v2")]
    [InlineData("opus")]
    [InlineData("A1")]
    public void A_valid_other_id_is_accepted(string id) => Assert.Null(ModelIds.Problem("roles.implementer.model", id));

    [Fact]
    public void Valid_models_give_no_problems() => Assert.Empty(SetupService.ModelProblems(ConfigWithModels()));
}
