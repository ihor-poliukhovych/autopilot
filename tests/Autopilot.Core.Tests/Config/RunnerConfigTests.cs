using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Config;

/// <summary>The runner setting of a project and a role (ADR 0195): each value is read, a role wins, and no key is stored.</summary>
public sealed class RunnerConfigTests
{
    [Fact]
    public void Default_settings_use_the_subscription_for_every_role()
    {
        var config = new AutopilotConfig();

        Assert.Equal(RunnerKinds.Subscription, config.Runner);
        Assert.All(Enum.GetValues<AgentRole>(), role => Assert.Equal(RunnerKinds.Subscription, RunnerKinds.Resolve(config, config.Roles.For(role))));
        Assert.Equal(RunnerKinds.DefaultKeyVariable, RunnerKinds.KeyVariable(config));
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Theory]
    [InlineData("subscription")]
    [InlineData("api")]
    [InlineData("bedrock")]
    [InlineData("vertex")]
    public void Each_runner_value_is_read_from_the_project_and_from_a_role(string runner)
    {
        var project = JsonSerializer.Deserialize<AutopilotConfig>("{\"runner\":\"" + runner + "\"}", ConfigLoader.JsonOptions)!;
        var role = JsonSerializer.Deserialize<AutopilotConfig>("{\"roles\":{\"implementer\":{\"runner\":\"" + runner + "\"}}}", ConfigLoader.JsonOptions)!;

        Assert.Equal(runner, RunnerKinds.Resolve(project, project.Roles.Implementer));
        Assert.Equal(runner, RunnerKinds.Resolve(role, role.Roles.Implementer));
        Assert.Equal(RunnerKinds.Subscription, RunnerKinds.Resolve(role, role.Roles.Triage));
    }

    [Fact]
    public void A_role_runner_wins_over_the_project_runner()
    {
        var config = new AutopilotConfig
        {
            Runner = RunnerKinds.Api,
            Roles = new RolesConfig { Reviewer = RoleConfig.ImplementerDefault with { Runner = RunnerKinds.Subscription } },
        };

        Assert.Equal(RunnerKinds.Api, RunnerKinds.Resolve(config, config.Roles.Implementer));
        Assert.Equal(RunnerKinds.Subscription, RunnerKinds.Resolve(config, config.Roles.Reviewer));
    }

    [Fact]
    public void An_unknown_runner_and_a_key_in_place_of_a_variable_name_are_problems_that_do_not_repeat_the_value()
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { Runner = "gpu", ApiKeyVariable = "sk-ant-api03-secret-value" });

        Assert.Contains(problems, p => p.StartsWith("runner is \"gpu\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("apiKeyVariable must be the name", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, p => p.Contains("secret-value", StringComparison.Ordinal));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Roles = new RolesConfig { Triage = RoleConfig.TriageDefault with { Runner = "gpu" } } }),
            p => p.StartsWith("roles.triage.runner is \"gpu\"", StringComparison.Ordinal));
    }

    [Fact]
    public void The_key_variable_cannot_be_passed_on_to_build_and_test_commands()
    {
        var problems = ConfigLoader.Validate(new AutopilotConfig { ApiKeyVariable = "MY_KEY", PassEnvironment = ["my_key"] });

        Assert.Contains(problems, p => p.Contains("is the apiKeyVariable", StringComparison.Ordinal));
    }
}
