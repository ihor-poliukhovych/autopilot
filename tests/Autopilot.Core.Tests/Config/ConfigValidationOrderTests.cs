using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Config;

public sealed class ConfigValidationOrderTests
{
    [Fact]
    public void Problems_in_several_subjects_come_in_the_order_the_validator_checks_them()
    {
        var config = new AutopilotConfig
        {
            BaseBranch = "",
            Trust = "bogus",
            CommitStyle = "bogus",
            Intake = new IntakeConfig { Github = new GithubIntakeConfig { Repository = "bad" } },
            Pool = new PoolConfig { Concurrency = 0 },
            Runner = "bogus",
            Gate = new GateConfig { MaxFilesChanged = 0 },
            PassEnvironment = [""],
        };

        var problems = ConfigLoader.Validate(config);

        Assert.Equal(
            [
                "baseBranch is empty. Set it to the branch agent work starts from, for example \"main\".",
                $"trust is \"bogus\". Use one of: {string.Join(", ", TrustLevels.All)}.",
                $"commitStyle is \"bogus\". Use one of: {string.Join(", ", CommitStyles.All)}.",
                "intake.github.repository must look like owner/name, for example \"acme/widgets\".",
                $"pool.concurrency is 0. Use a number from 1 to {PoolConfig.MaxConcurrency}.",
                $"runner is \"bogus\". Use one of: {string.Join(", ", RunnerKinds.All)}, or remove it.",
                "gate.maxFilesChanged is 0. It must be greater than 0.",
                "passEnvironment has an empty entry. Remove it.",
            ],
            problems);
    }

    [Fact]
    public void Each_subject_validator_reports_its_own_problem_when_called_directly()
    {
        var problems = new List<string>();

        ProjectBasicsValidator.Git(new AutopilotConfig { BranchPrefix = " " }, problems);
        Assert.Contains("branchPrefix is empty. Use something like \"autopilot/\" so agent branches are easy to spot.", problems);

        problems.Clear();
        KnowledgeValidator.Check(new AutopilotConfig { Trust = "bogus" }, problems);
        Assert.Equal([$"trust is \"bogus\". Use one of: {string.Join(", ", TrustLevels.All)}."], problems);

        problems.Clear();
        IntakeValidator.Github(new GithubIntakeConfig { Repository = "bad" }, problems);
        Assert.Equal(["intake.github.repository must look like owner/name, for example \"acme/widgets\"."], problems);

        problems.Clear();
        SyncValidator.OnChange(new SyncOnChangeConfig { Command = "run.sh", Events = [] }, problems);
        Assert.Equal(["sync.onChange.command is set but sync.onChange.events is empty. List the events that run it, or remove the command."], problems);

        problems.Clear();
        PoolValidator.Check(new AutopilotConfig { Pool = new PoolConfig { Concurrency = 0 } }, problems);
        Assert.Equal([$"pool.concurrency is 0. Use a number from 1 to {PoolConfig.MaxConcurrency}."], problems);

        problems.Clear();
        ModelValidator.Runner(new AutopilotConfig { Runner = "bogus" }, problems);
        Assert.Equal([$"runner is \"bogus\". Use one of: {string.Join(", ", RunnerKinds.All)}, or remove it."], problems);

        problems.Clear();
        GateValidator.Check(new AutopilotConfig { Gate = new GateConfig { MaxFilesChanged = 0 } }, problems);
        Assert.Equal(["gate.maxFilesChanged is 0. It must be greater than 0."], problems);

        problems.Clear();
        AgentRolesValidator.Spec(new AutopilotConfig { Spec = null! }, problems);
        Assert.Equal(["spec is missing. Remove the \"spec\" key to use the defaults."], problems);

        problems.Clear();
        VerifyValidator.Check(new AutopilotConfig { Verify = new VerifyConfig { Environments = ["qa"] } }, problems);
        Assert.Equal(["verify.environments has \"qa\". Use \"dev\" or \"prod\"."], problems);

        problems.Clear();
        ReviewValidator.SecondOpinion(new AutopilotConfig { SecondOpinion = new SecondOpinionConfig { Enabled = true } }, problems);
        Assert.Single(problems);
        Assert.StartsWith("secondOpinion.model is empty", problems[0], StringComparison.Ordinal);

        problems.Clear();
        EnvironmentValidator.PassEnvironment(new AutopilotConfig { PassEnvironment = ["ANTHROPIC_API_KEY"] }, problems);
        Assert.StartsWith("passEnvironment entry \"ANTHROPIC_API_KEY\" is not allowed", Assert.Single(problems), StringComparison.Ordinal);
    }

    [Fact]
    public void The_mcp_validator_and_the_loader_agree_on_icon_problems()
    {
        var problems = new List<string>();
        McpValidator.Check(new AutopilotConfig { Mcp = [new McpServerAccess { Server = "a__b" }] }, problems);

        Assert.StartsWith("mcp has the server name \"a__b\"", Assert.Single(problems), StringComparison.Ordinal);
        Assert.Equal("is absolute. Use a path relative to the project's config folder.", ConfigLoader.McpIconProblem("/x.png"));
    }
}
