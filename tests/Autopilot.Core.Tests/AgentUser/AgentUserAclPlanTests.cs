using Autopilot.Core.AgentUser;

namespace Autopilot.Core.Tests.AgentUser;

/// <summary>#886: the planner is pure; these tests use made-up paths and never touch an access list.</summary>
public sealed class AgentUserAclPlanTests
{
    private const string Sid = "S-1-5-21-1-2-3-1001";

    private static readonly string Base = Path.Combine(Path.GetTempPath(), "acl-plan-tests");
    private static readonly string Profile = Path.Combine(Base, "profile");
    private static readonly string Workspace = Path.Combine(Profile, ".autopilot");
    private static readonly string Worktrees = Path.Combine(Base, "worktrees");
    private static readonly string Install = Path.Combine(Base, "install");
    private static readonly string Repo = Path.Combine(Profile, "src", "demo");

    private static AgentUserAclInput Input(
        string? worktrees = null, string? install = null, string[]? keys = null, string[]? repos = null, string? sid = null) =>
        new(Workspace, worktrees ?? Worktrees, install ?? Install, sid ?? Sid, keys ?? ["alpha", "beta"], Profile, repos ?? [Repo]);

    private static string[] Lines(AgentUserAclInput input) => [.. AgentUserAclPlan.Create(input).Select(r => r.Format())];

    [Fact]
    public void Grants_Modify_on_the_worktrees_root_and_on_each_run_folders_directory()
    {
        var lines = Lines(Input());

        Assert.Contains($"Allow Modify {Worktrees}", lines);
        Assert.Contains($"Allow Modify {Path.Combine(Workspace, "projects", "alpha", "out", "runs")}", lines);
        Assert.Contains($"Allow Modify {Path.Combine(Workspace, "projects", "beta", "out", "runs")}", lines);
    }

    [Fact]
    public void Grants_Read_and_Execute_on_the_install_folder_and_denies_Read_on_the_settings_files()
    {
        var lines = Lines(Input(keys: ["alpha"]));

        Assert.Contains($"Allow ReadAndExecute {Install}", lines);
        Assert.Contains($"Deny Read {Path.Combine(Workspace, "projects", "alpha", "autopilot.json")}", lines);
        Assert.Contains($"Deny Read {Path.Combine(Workspace, "projects", "alpha", "kb-starters.json")}", lines);
        Assert.Contains($"Deny Read {Path.Combine(Workspace, "projects", "alpha", ".mcp.json")}", lines);
        Assert.Equal(6, lines.Length);
    }

    [Fact]
    public void Every_rule_is_for_the_agent_sid_and_has_no_rule_on_the_database_or_the_ui_key()
    {
        var rules = AgentUserAclPlan.Create(Input());

        Assert.All(rules, r => Assert.Equal(Sid, r.Sid));
        Assert.DoesNotContain(rules, r => r.Path.EndsWith("autopilot.db", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Has_no_rule_on_the_profile_root_or_on_the_main_repository_git_folder()
    {
        var rules = AgentUserAclPlan.Create(Input());

        Assert.DoesNotContain(rules, r => string.Equals(r.Path, Profile, StringComparison.OrdinalIgnoreCase));
        var git = Path.Combine(Repo, ".git");
        Assert.DoesNotContain(rules, r => r.Path.StartsWith(git, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Refuses_a_grant_on_the_profile_root_or_a_folder_that_contains_it()
    {
        Assert.Throws<ArgumentException>(() => AgentUserAclPlan.Create(Input(worktrees: Profile)));
        Assert.Throws<ArgumentException>(() => AgentUserAclPlan.Create(Input(install: Path.GetDirectoryName(Profile)!)));
    }

    [Fact]
    public void Refuses_a_grant_on_the_git_folder_or_on_the_repository_that_contains_it()
    {
        Assert.Throws<ArgumentException>(() => AgentUserAclPlan.Create(Input(worktrees: Path.Combine(Repo, ".git"))));
        Assert.Throws<ArgumentException>(() => AgentUserAclPlan.Create(Input(worktrees: Path.Combine(Repo, ".git", "worktrees"))));
        Assert.Throws<ArgumentException>(() => AgentUserAclPlan.Create(Input(worktrees: Repo)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("alice")]
    [InlineData("S-1-5")]
    [InlineData("S-1-5-21-1; calc")]
    public void Refuses_a_value_that_is_not_a_sid(string sid) =>
        Assert.Throws<ArgumentException>(() => AgentUserAclPlan.Create(Input(sid: sid)));

    [Fact]
    public void Refuses_a_project_key_that_could_leave_the_workspace() =>
        Assert.Throws<ArgumentException>(() => AgentUserAclPlan.Create(Input(keys: ["..", "x"])));

    [Fact]
    public void The_plan_is_the_same_for_the_same_input_in_any_project_order() =>
        Assert.Equal(Lines(Input(keys: ["alpha", "beta"])), Lines(Input(keys: ["beta", "alpha", "beta"])));
}
