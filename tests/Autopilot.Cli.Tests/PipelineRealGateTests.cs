using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.TestSupport;

namespace Autopilot.Cli.Tests;

/// <summary>The pipeline with the real facts collector and a fake dotnet on PATH, apart from <see cref="PipelineTests"/>: only this test changes PATH.</summary>
[Trait("Category", "E2E")]
[Collection(ProcessStateCollection.Name)]
public sealed class PipelineRealGateTests
{
    [Fact]
    public async Task Real_gate_and_facts_collector_pass_a_small_tested_change()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The fake dotnet that writes TRX files is a cmd script.
        }

        using var fake = new GateFactsCollectorTests.FakeDotnetOnPath();
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
            ["result.trx"] = GateFactsCollectorTests.Trx(2, 0),
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        // ADR 0191: the test class must fail on the base. Here the base lacks Calc.Add, so the build fails once the test file
        // is copied onto it (DoesNotBuildOnBase); on the plain base (no test file) and on the head it succeeds.
        var config = PipelineTests.Config with
        {
            Commands = new CommandsConfig { Build = "if exist tests\\CalcTests.cs findstr /c:\"Add(int\" src\\Calc.cs >nul", Test = "dotnet test" },
        };
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = PipelineTests.ScriptedRunner(reviewerAsksForChanges: false,
                testFile: "namespace Demo.Tests;\npublic class CalcTests { [Fact] public void Add() { } }\n"),
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new GateFactsCollector(repo.Git, config, repo.WorktreeRoot),
            WorktreeRoot = repo.WorktreeRoot,
        });

        var summary = await pipeline.RunAsync(1, CancellationToken.None);

        var result = Assert.Single(summary.Implemented);
        Assert.True(result.Outcome == ImplementOutcome.Published,
            result.Message + string.Join("; ", result.Decision?.Findings.Select(f => f.RuleId + ": " + f.Message) ?? []));
        Assert.Empty(Directory.GetDirectories(repo.WorktreeRoot));
    }
}
