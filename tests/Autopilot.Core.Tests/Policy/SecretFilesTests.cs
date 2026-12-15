using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Policy;

/// <summary>ADR 0184: Read and Grep do not open the worktree's secret files unless the project allow-list names them.</summary>
public class SecretFilesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "wt");

    private static ToolPolicy Policy(IReadOnlyList<string>? readable = null) => new(
        AgentRole.Implementer,
        Root,
        ["Read", "Grep", "Glob", "Edit", "Write"],
        ["src/**", "tests/**"],
        [".autopilot/**"],
        ["dotnet build"],
        10,
        Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "counter"),
        SecretFilesReadable: readable);

    private static PolicyDecision Eval(string tool, object input, ToolPolicy? policy = null) =>
        ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonSerializer.SerializeToElement(input)), policy ?? Policy(), 1);

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData(".env.production")]
    [InlineData("src/Api/.env")]
    [InlineData("src/Api/appsettings.Development.json")]
    [InlineData("src/Api/appsettings.Production.json")]
    [InlineData("APPSETTINGS.STAGING.JSON")]
    [InlineData("src\\Api\\appsettings.Local.json")]
    public void A_secret_file_is_denied_for_Read_with_the_reason(string path)
    {
        var decision = Eval("Read", new { file_path = path });

        Assert.False(decision.Allowed);
        Assert.Contains("secret file", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("secretFilesReadable", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_full_path_of_a_secret_file_inside_the_worktree_is_denied_too()
    {
        var decision = Eval("Read", new { file_path = Path.Combine(Root, ".env") });

        Assert.False(decision.Allowed);
        Assert.Contains("secret file", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("src/Api/appsettings.json")]
    [InlineData(".env.example")]
    [InlineData(".env.sample")]
    [InlineData(".envrc")]
    [InlineData("src/environment.cs")]
    [InlineData("docs/appsettings.md")]
    [InlineData("src/App.cs")]
    public void Other_files_are_read_as_before(string path) =>
        Assert.True(Eval("Read", new { file_path = path }).Allowed);

    [Fact]
    public void Grep_of_a_secret_file_or_a_glob_that_names_one_is_denied_but_a_folder_search_is_not()
    {
        Assert.False(Eval("Grep", new { pattern = "password", path = "src/Api/appsettings.Development.json" }).Allowed);
        Assert.False(Eval("Grep", new { pattern = "password", path = ".env" }).Allowed);
        Assert.False(Eval("Grep", new { pattern = "password", glob = "appsettings.*.json" }).Allowed);
        Assert.False(Eval("Grep", new { pattern = "password", glob = ".env*" }).Allowed);
        Assert.True(Eval("Grep", new { pattern = "password", path = "src" }).Allowed);
        Assert.True(Eval("Grep", new { pattern = "password", glob = "*.cs" }).Allowed);
    }

    [Fact]
    public void The_project_allow_list_opens_the_files_it_names_and_only_those()
    {
        var policy = Policy(["src/Api/appsettings.Development.json", "**/.env.test"]);

        Assert.True(Eval("Read", new { file_path = "src/Api/appsettings.Development.json" }, policy).Allowed);
        Assert.True(Eval("Read", new { file_path = "tests/Api/.env.test" }, policy).Allowed);
        Assert.False(Eval("Read", new { file_path = "src/Api/appsettings.Production.json" }, policy).Allowed);
        Assert.False(Eval("Read", new { file_path = ".env" }, policy).Allowed);
        Assert.True(Eval("Grep", new { pattern = "x", path = "src/Api/appsettings.Development.json" }, policy).Allowed);
    }

    [Fact]
    public void Writing_a_secret_file_still_follows_the_write_rules_and_Glob_lists_names_only()
    {
        Assert.False(Eval("Write", new { file_path = ".env", content = "x" }).Allowed);
        Assert.True(Eval("Glob", new { pattern = "**/appsettings.*.json" }).Allowed);
    }
}
