using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Knowledge;

namespace Autopilot.Cli.Tests;

/// <summary>The project skill reaches every agent a command starts, and no command can make a runner that leaves it out.</summary>
public sealed class ProjectSkillCliTests
{
    [Fact]
    public async Task Triage_implementer_and_reviewer_all_get_the_project_skill()
    {
        using var temp = new TempFolder();
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var requests = new List<AgentRunRequest>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            requests.Add(request);
            if (request.Role == AgentRole.Implementer)
            {
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "hello.txt"), "hello\n");
                return FakeAgentRunner.Answer(new { summary = "Added hello.txt.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
            }

            return request.Role == AgentRole.Triage
                ? FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Trivial.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" })
                : FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        });

        async Task CliAsync(params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await CliApp.RunAsync([.. args, "--workspace", temp.Combine("ws")], new CliContext(TextReader.Null, output, error)
            {
                DoctorChecksTools = false,
                RunnerFactory = () => runner,
                FactsCollectorFactory = _ => new PassingFacts(),
                EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
                WorktreeRoot = repo.WorktreeRoot,
            });
            Assert.True(exit == 0, $"{string.Join(' ', args)} exited {exit}: {output}{error}");
        }

        await CliAsync("project", "add", "demo", "--repo", repo.Root);
        var dataFolder = temp.Combine("ws", "projects", "demo");
        ConfigLoader.Save(new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" },
            WritablePaths = ["**"],
        }, repo.Root, dataFolder);
        ProjectSkill.Save(repo.Root, dataFolder, "Greetings are written in lower case.", version: null);
        await CliAsync("task", "add", "Say hello", "--body", "Add hello.txt.", "--project", "demo");
        await CliAsync("triage", "--project", "demo");
        await CliAsync("implement", "1", "--project", "demo");

        foreach (var role in new[] { AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer })
        {
            Assert.Contains(requests, r => r.Role == role);
        }

        Assert.All(requests, r => Assert.Contains("Greetings are written in lower case.", r.SystemPrompt));
    }

    [Fact]
    public void Only_ProjectServices_makes_a_Claude_Code_runner()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Autopilot.slnx")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var offenders = Directory.EnumerateFiles(Path.Combine(folder.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("new ClaudeCodeRunner(", StringComparison.Ordinal)
                || File.ReadAllText(f).Contains("new Autopilot.ClaudeCode.ClaudeCodeRunner(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();

        Assert.Equal(["ProjectServices.cs"], offenders);
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 1, 0, string.Empty), evidence));
    }
}
