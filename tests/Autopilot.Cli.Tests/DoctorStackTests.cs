using Autopilot.Cli.Commands;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>Doctor compares the settings and the installed tools with the stack the repository has.</summary>
public sealed class DoctorStackTests
{
    private const string FrontEndManifest = """{ "engines": { "node": ">=20 <21" }, "scripts": { "build": "vite build", "test": "vitest run" } }""";

    private static async Task<TestRepo> FrontEndAsync(bool withTests = true)
    {
        var files = new Dictionary<string, string> { ["package.json"] = FrontEndManifest, ["package-lock.json"] = "{}", ["src/App.tsx"] = "export {};\n" };
        if (withTests)
        {
            files["src/App.test.tsx"] = "test('x', () => {});\n";
        }

        return await TestRepo.CreateAsync(files);
    }

    private static Task<IReadOnlyList<CheckResult>> RunAsync(TestRepo repo, AutopilotConfig config)
    {
        ConfigLoader.Save(config with { WritablePaths = ["src/**"] }, repo.Root);
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot", "tasks"));
        return DoctorCommand.RunChecksAsync(repo.Root, new DoctorOptions { SkipBuild = true, CheckTools = false, WorktreeRoot = repo.WorktreeRoot }, TextWriter.Null, CancellationToken.None);
    }

    // #333
    [Fact]
    public async Task Dotnet_only_agent_commands_in_a_node_repository_are_a_warning()
    {
        using var repo = await FrontEndAsync();

        var results = await RunAsync(repo, new AutopilotConfig());

        var check = results.Single(r => r.Name == "agent commands");
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("npm run", check.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Detected_agent_commands_pass()
    {
        using var repo = await FrontEndAsync();
        var config = AnalysisApplier.ToConfig(await ProjectAnalyzer.AnalyzeAsync(repo.Root));

        var results = await RunAsync(repo, config);

        Assert.Equal(CheckStatus.Ok, results.Single(r => r.Name == "agent commands").Status);
    }
}
