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
}
