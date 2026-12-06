using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Tests;

public class TaskPathsTests
{
    private static readonly WorkItem Item = new("685", "Audit", "Only this one file may change.", []);

    [Fact]
    public void Triage_result_round_trips_task_paths()
    {
        var result = new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, TaskPaths: ["docs/AUDIT.md"]);

        var back = JsonSerializer.Deserialize<TriageResult>(JsonSerializer.Serialize(result, ConfigLoader.JsonOptions), ConfigLoader.JsonOptions);

        Assert.Equal(["docs/AUDIT.md"], back!.TaskPaths);
    }

    [Fact]
    public void Old_triage_record_without_task_paths_still_loads()
    {
        const string old = """{"label":"AgentReady","reason":"ok","acceptanceCriteria":["a"],"risk":"Low"}""";

        var back = JsonSerializer.Deserialize<TriageResult>(old, ConfigLoader.JsonOptions);

        Assert.NotNull(back);
        Assert.Null(back.TaskPaths);
    }

    [Fact]
    public void Prompts_name_the_task_paths_only_when_set()
    {
        var limited = new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, TaskPaths: ["docs/AUDIT.md"]);
        var open = limited with { TaskPaths = null };

        Assert.Contains("Paths this task allows", PromptLibrary.ImplementerPrompt(Item, limited, ["src/**"], new CommandsConfig()));
        Assert.Contains("`docs/AUDIT.md`", PromptLibrary.ReviewerPrompt(Item, limited, "diff"));
        Assert.DoesNotContain("Paths this task allows", PromptLibrary.ImplementerPrompt(Item, open, ["src/**"], new CommandsConfig()));
        Assert.DoesNotContain("allows changes only", PromptLibrary.ReviewerPrompt(Item, open, "diff"));
    }

    [Fact]
    public void Declared_paths_line_wins_over_triage_task_paths()
    {
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, TaskPaths: ["src/**"]);

        var scoped = Autopilot.Core.Gate.TaskScope.WithDeclaredPaths(triage, "Do it.\nPaths: docs/AUDIT.md, `docs/x/**`");

        Assert.Equal(["docs/AUDIT.md", "docs/x/**"], scoped.TaskPaths);
    }

    [Fact]
    public void Without_a_paths_line_triage_task_paths_stay()
    {
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, TaskPaths: ["src/**"]);

        Assert.Same(triage, Autopilot.Core.Gate.TaskScope.WithDeclaredPaths(triage, "No scope here."));
        Assert.Null(Autopilot.Core.Gate.TaskScope.WithDeclaredPaths(triage with { TaskPaths = null }, null).TaskPaths);
    }
}
