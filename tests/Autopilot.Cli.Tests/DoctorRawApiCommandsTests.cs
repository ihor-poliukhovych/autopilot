using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>The doctor check that warns when a role's allowedCommands let an agent call an API directly.</summary>
public sealed class DoctorRawApiCommandsTests
{
    private static AutopilotConfig WithImplementerCommands(params string[] commands) => new AutopilotConfig() with
    {
        Roles = new RolesConfig { Implementer = RoleConfig.ImplementerDefault with { AllowedCommands = ["dotnet build", .. commands] } },
    };

    [Theory]
    [InlineData("az")]
    [InlineData("gh")]
    [InlineData("curl")]
    [InlineData("wget")]
    [InlineData("Invoke-RestMethod")]
    [InlineData("irm")]
    [InlineData("Invoke-WebRequest")]
    [InlineData("iwr")]
    public void Each_raw_api_command_is_a_warning_naming_role_and_entry(string command)
    {
        var check = DoctorCommand.RawApiCommandsCheck(WithImplementerCommands(command));

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal(DoctorCommand.RawApiCheckName, check.Name);
        Assert.Contains($"roles.implementer: \"{command}\"", check.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet build", check.Detail, StringComparison.Ordinal);
        Assert.NotNull(check.Fix);
        Assert.Contains("Remove", check.Fix, StringComparison.Ordinal);
        Assert.Contains("registry tools", check.Fix, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CURL")]
    [InlineData("curl.exe")]
    [InlineData("Curl.EXE -s https://example.com")]
    [InlineData("gh pr list")]
    [InlineData("az boards work-item show")]
    [InlineData("invoke-restmethod -Uri x")]
    [InlineData(@"C:\tools\curl.exe")]
    [InlineData("/usr/bin/wget -q")]
    [InlineData("  iwr  ")]
    public void Case_prefix_path_and_exe_variants_are_warnings(string entry)
    {
        var check = DoctorCommand.RawApiCommandsCheck(WithImplementerCommands(entry));

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains($"\"{entry}\"", check.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("curly")]
    [InlineData("ghost")]
    [InlineData("azure-cli-docs")]
    [InlineData("git log")]
    [InlineData("dotnet test")]
    public void Similar_but_different_commands_are_not_raw_api(string entry)
    {
        Assert.False(DoctorCommand.IsRawApiCommand(entry));
    }

    [Fact]
    public void Default_role_configs_are_ok()
    {
        var check = DoctorCommand.RawApiCommandsCheck(new AutopilotConfig());

        Assert.Equal(CheckStatus.Ok, check.Status);
        Assert.Equal(DoctorCommand.RawApiCheckName, check.Name);
    }

    [Fact]
    public void Triage_and_reviewer_roles_are_checked_too()
    {
        var config = new AutopilotConfig() with
        {
            Roles = new RolesConfig
            {
                Triage = RoleConfig.TriageDefault with { AllowedCommands = ["gh issue view"] },
                Reviewer = RoleConfig.ReviewerDefault with { AllowedCommands = ["git diff", "az repos pr show"] },
            },
        };

        var check = DoctorCommand.RawApiCommandsCheck(config);

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("roles.triage: \"gh issue view\"", check.Detail, StringComparison.Ordinal);
        Assert.Contains("roles.reviewer: \"az repos pr show\"", check.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("roles.implementer", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_output_includes_the_check()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/App.cs"] = "class App { }\n" });
        Assert.Equal(0, await CliApp.RunAsync(["init", "--project", repo.Root], new CliContext(TextReader.Null, new StringWriter(), new StringWriter())));
        var config = ConfigLoader.Load(repo.Root);
        ConfigLoader.Save(config with
        {
            Commands = new CommandsConfig { Build = "echo built", Test = "echo tested" },
            Roles = config.Roles with { Implementer = config.Roles.Implementer with { AllowedCommands = [.. config.Roles.Implementer.AllowedCommands, "curl.exe"] } },
        }, repo.Root);

        var output = new StringWriter();
        var options = new DoctorOptions { SkipBuild = true, CheckTools = false, WorktreeRoot = repo.WorktreeRoot, AppContainerDetector = () => false };
        var results = await DoctorCommand.RunChecksAsync(repo.Root, options, output, CancellationToken.None);

        var check = Assert.Single(results, r => r.Name == DoctorCommand.RawApiCheckName);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("WARN  raw api commands:", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("roles.implementer: \"curl.exe\"", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Target_branches_are_the_unshipped_releases_and_the_final_pull_request_target()
    {
        var config = new AutopilotConfig
        {
            Releases = new ReleasesConfig
            {
                Items =
                [
                    new ReleaseConfig { Name = "8.0", Branch = "release/8.0", State = ReleaseStates.Shipped },
                    new ReleaseConfig { Name = "8.1", Branch = "release/8.1", State = ReleaseStates.Current },
                ],
            },
            Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true, BaseBranch = "release/8.1" } },
        };

        Assert.Equal(["release/8.1"], DoctorCommand.TargetBranches(config));
        Assert.Empty(DoctorCommand.TargetBranches(new AutopilotConfig()));
    }
}
