using Autopilot.Core.Analysis;
using Autopilot.Core.Config;

namespace Autopilot.Core.Tests;

public sealed class StackProfileTests
{
    private const string FrontEndManifest = """
        {
          "packageManager": "pnpm@9.12.0",
          "engines": { "node": ">=20.11 <21" },
          "scripts": { "build": "vite build", "test": "vitest run", "lint": "eslint .", "typecheck": "tsc --noEmit" },
          "devDependencies": { "typescript": "5.6.0", "eslint": "9.0.0", "vitest": "2.1.0" }
        }
        """;

    private static AnalyzerFolder FrontEnd() => new AnalyzerFolder("web-app")
        .File("package.json", FrontEndManifest).File("pnpm-lock.yaml").File("tsconfig.json", "{}")
        .File("src/App.tsx").File("src/App.test.tsx").File("src/components/Button.spec.ts").File("src/components/__snapshots__/Button.spec.ts.snap");

    private static AnalyzerFolder Dotnet() => new AnalyzerFolder("shop")
        .File("Shop.slnx").File("src/Shop/Shop.csproj").File("tests/Shop.Tests/Shop.Tests.csproj").File("tests/Shop.Tests/CartTests.cs");

    // #333
    [Fact]
    public async Task A_front_end_project_lets_the_implementer_run_its_package_manager_scripts_and_tools()
    {
        using var folder = FrontEnd().Repository();

        var config = AnalysisApplier.ToConfig(await folder.AnalyzeAsync());

        var allowed = config.Roles.Implementer.AllowedCommands;
        Assert.Contains("pnpm install", allowed);
        Assert.Contains("pnpm run", allowed);
        Assert.Contains("pnpm run lint", allowed);
        Assert.Contains("pnpm run typecheck", allowed);
        Assert.Contains("pnpm exec tsc", allowed);
        Assert.Contains("pnpm exec eslint", allowed);
        Assert.Contains("pnpm exec vitest", allowed);
        Assert.Contains("node", allowed);
        Assert.Contains("git diff", allowed);
        Assert.Contains("git status", allowed);
        Assert.DoesNotContain("dotnet build", allowed);
        Assert.DoesNotContain("dotnet test", allowed);
    }

    [Fact]
    public async Task An_npm_project_gets_npm_commands_with_evidence()
    {
        using var folder = new AnalyzerFolder("site")
            .File("package.json", """{ "scripts": { "build": "next build", "test": "jest" }, "devDependencies": { "jest": "29.0.0" } }""")
            .File("package-lock.json", "{}").File("src/index.ts").Repository();

        var analysis = await folder.AnalyzeAsync();

        Assert.Contains(analysis.AgentCommands, c => c.Value == "npm ci" && c.Evidence.Contains("package-lock.json", StringComparison.Ordinal));
        Assert.Contains(analysis.AgentCommands, c => c.Value == "npx jest");
        Assert.DoesNotContain(analysis.AgentCommands, c => c.Value.StartsWith("dotnet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dotnet_project_keeps_the_old_implementer_commands()
    {
        using var folder = Dotnet().Repository();

        var config = AnalysisApplier.ToConfig(await folder.AnalyzeAsync());

        Assert.Equal(RoleConfig.ImplementerDefault.AllowedCommands, config.Roles.Implementer.AllowedCommands);
    }

    [Fact]
    public async Task A_node_project_without_a_solution_gets_npm_commands_for_every_role_and_no_dotnet_or_autopilot_ui_path()
    {
        using var folder = new AnalyzerFolder("site")
            .File("package.json", """{ "scripts": { "build": "ng build", "test": "jest" }, "devDependencies": { "jest": "29.0.0" } }""")
            .File("package-lock.json", "{}").File("src/index.ts").Repository();

        var config = AnalysisApplier.ToConfig(await folder.AnalyzeAsync());

        foreach (var role in new[] { config.Roles.RedTest, config.Roles.Reviewer, config.Roles.Implementer })
        {
            Assert.Contains("npm test", role.AllowedCommands);
            Assert.Contains("npx jest", role.AllowedCommands);
            Assert.DoesNotContain(role.AllowedCommands, c => c.StartsWith("dotnet", StringComparison.Ordinal));
        }

        Assert.Contains("git log", config.Roles.Reviewer.AllowedCommands);
        Assert.DoesNotContain(config.Spec.UiPaths, p => p.Contains("Autopilot", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dotnet_project_keeps_dotnet_commands_for_red_test_and_reviewer()
    {
        using var folder = Dotnet().Repository();

        var config = AnalysisApplier.ToConfig(await folder.AnalyzeAsync());

        Assert.Equal(RoleConfig.RedTestDefault.AllowedCommands, config.Roles.RedTest.AllowedCommands);
        Assert.Equal(RoleConfig.ReviewerDefault.AllowedCommands, config.Roles.Reviewer.AllowedCommands);
    }

    // #334
    [Fact]
    public async Task A_front_end_project_counts_specs_next_to_the_code_as_tests()
    {
        using var folder = FrontEnd().Repository();

        var analysis = await folder.AnalyzeAsync();
        var config = AnalysisApplier.ToConfig(analysis);

        Assert.Contains("**/*.test.*", config.Gate.TestPaths);
        Assert.Contains("**/*.spec.*", config.Gate.TestPaths);
        Assert.Contains("**/__snapshots__/**", config.Gate.TestPaths);
        Assert.DoesNotContain("**/*Tests.cs", config.Gate.TestPaths);
        Assert.Contains(analysis.TestPaths, d => d.Value == "**/*.test.*" && d.Evidence.Contains("1 file(s) match", StringComparison.Ordinal));
        Assert.True(Autopilot.Core.Paths.GlobMatcher.IsMatch("src/App.test.tsx", config.Gate.TestPaths));
        Assert.False(Autopilot.Core.Paths.GlobMatcher.IsMatch("src/App.tsx", config.Gate.TestPaths));
    }

    [Fact]
    public async Task A_front_end_project_without_tests_gets_a_warning_and_the_usual_spec_patterns()
    {
        using var folder = new AnalyzerFolder("bare").File("package.json", """{ "scripts": { "build": "vite build" } }""").File("src/main.ts").Repository();

        var analysis = await folder.AnalyzeAsync();

        Assert.Contains("**/*.test.*", analysis.TestPaths.Select(d => d.Value));
        Assert.All(analysis.TestPaths, d => Assert.Equal(Confidence.Low, d.Confidence));
        Assert.Contains(analysis.Warnings, w => w.Contains("test change", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dotnet_project_keeps_the_old_test_patterns()
    {
        using var folder = Dotnet().Repository();

        var config = AnalysisApplier.ToConfig(await folder.AnalyzeAsync());

        Assert.Equal(new GateConfig().TestPaths, config.Gate.TestPaths);
    }

    // #339
    [Fact]
    public void A_front_end_project_needs_node_and_its_package_manager_in_the_required_versions()
    {
        using var folder = FrontEnd();

        var tools = StackProfile.Read(folder.Root).Tools;

        Assert.Equal(["node", "pnpm"], tools.Select(t => t.Name).ToArray());
        Assert.Equal(">=20.11 <21", tools[0].Range);
        Assert.Contains("engines.node", tools[0].Evidence, StringComparison.Ordinal);
        Assert.Equal("9.12.0", tools[1].Range);
    }

    [Fact]
    public void The_node_version_is_read_from_nvmrc_or_the_pipeline_when_package_json_has_no_engines()
    {
        using var nvm = new AnalyzerFolder("a").File("package.json", "{}").File(".nvmrc", "v18.19.0\n");
        using var pipeline = new AnalyzerFolder("b").File("package.json", "{}").File(".github/workflows/ci.yml", "steps:\n  - uses: actions/setup-node@v4\n    with:\n      node-version: '22.x'\n");

        Assert.Equal("18.19.0", StackProfile.Read(nvm.Root).Tools.Single(t => t.Name == "node").Range);
        Assert.Equal("22.x", StackProfile.Read(pipeline.Root).Tools.Single(t => t.Name == "node").Range);
    }

    [Fact]
    public void A_dotnet_project_still_needs_dotnet_only()
    {
        using var folder = Dotnet();

        Assert.Equal(["dotnet"], StackProfile.Read(folder.Root).Tools.Select(t => t.Name).ToArray());
    }

    [Theory]
    [InlineData("v20.11.1", ">=20.11 <21", true)]
    [InlineData("v20.10.0", ">=20.11 <21", false)]
    [InlineData("v21.0.0", ">=20.11 <21", false)]
    [InlineData("v20.3.0", "^20.1", true)]
    [InlineData("v21.0.0", "^20.1", false)]
    [InlineData("v18.19.2", "~18.19.0", true)]
    [InlineData("v18.20.0", "~18.19.0", false)]
    [InlineData("v22.4.0", "22.x", true)]
    [InlineData("v22.4.0", "20", false)]
    [InlineData("v20.1.0", "18 || 20", true)]
    [InlineData("v19.0.0", "18 - 20", true)]
    [InlineData("v21.0.0", "18 - 20", false)]
    [InlineData("9.12.0", "9.12.0", true)]
    [InlineData("9.11.0", "9.12.0", false)]
    public void Version_ranges_are_compared_like_npm(string version, string range, bool expected) =>
        Assert.Equal(expected, StackProfile.Satisfies(version, range));

    [Fact]
    public void An_unreadable_range_is_not_guessed() => Assert.Null(StackProfile.Satisfies("v20.0.0", "lts/iron"));
}
