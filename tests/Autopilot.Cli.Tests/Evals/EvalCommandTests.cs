using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests.Evals;

[Trait("Category", "E2E")]
public sealed class EvalCommandTests
{
    private static CliContext Context(TestRepo repo, IAgentRunner runner) => new(TextReader.Null, new StringWriter(), new StringWriter())
    {
        RunnerFactory = () => runner,
        FactsCollectorFactory = _ => new EvalTestProject.PassingFacts(),
        EvaluateGate = EvalTestProject.Gate,
        WorktreeRoot = repo.WorktreeRoot,
    };

    [Fact]
    public async Task Eval_runs_the_cases_writes_the_report_and_exits_0_even_with_failures()
    {
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            [".autopilot/evals/e04-wrong/case.json"] = """{ "workItem": "003", "expect": { "triage": "agent-ready", "outcome": ["published"] } }""",
            [".autopilot/evals/e04-wrong/hidden/tests/acceptance.txt"] = "x\n",
        });
        var context = Context(repo, EvalTestProject.ScriptedRunner());

        var exit = await CliApp.RunAsync(["eval", "--runs", "1", "--project", repo.Root], context);

        var output = context.Out.ToString()!;
        Assert.True(exit == 0, output + context.Error);
        Assert.Contains("Eval: 4 case(s), 1 run(s) each", output);
        Assert.Contains("pass@1 75%", output);
        var folder = Assert.Single(Directory.GetDirectories(Path.Combine(repo.Root, ".autopilot", "out", "evals")));
        var markdown = File.ReadAllText(Path.Combine(folder, "report.md"));
        Assert.Contains("| e01-add | 1/1 | 100% | yes |", markdown);
        Assert.Contains("| e04-wrong | 0/1 | 0% | no |", markdown);
        Assert.Contains("### e04-wrong, run 1", markdown);
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "report.json")));
        Assert.Equal(4, json.RootElement.GetProperty("cases").GetArrayLength());
        Assert.False(Directory.Exists(Path.Combine(repo.Root, ".autopilot", "out", "runs")));
    }

    [Fact]
    public async Task Eval_gives_the_history_of_a_case_to_triage()
    {
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            [".autopilot/evals/e02-ask/case.json"] = """
                { "workItem": "002", "history": { "comments": ["Round half up."] }, "expect": { "outcome": ["needs-human"] } }
                """,
        });
        var runner = EvalTestProject.ScriptedRunner();

        var exit = await CliApp.RunAsync(["eval", "--case", "e02-ask", "--runs", "1", "--project", repo.Root], Context(repo, runner));

        Assert.Equal(0, exit);
        Assert.Contains("- Round half up.", Assert.Single(runner.Requests).Prompt);
    }

    /// <summary>A runner that stores a transcript and a folder for each session id it is given, like claude does.</summary>
    private sealed class SessionWritingRunner(IAgentRunner inner, string slug) : IAgentRunner
    {
        public AgentCapabilities Capabilities => AgentCapabilities.Resume;

        public List<string> Ids { get; } = [];

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            if (request.SessionId is { } id)
            {
                Ids.Add(id);
                File.WriteAllText(Path.Combine(slug, id + ".jsonl"), "x");
                Directory.CreateDirectory(Path.Combine(slug, id));
            }

            return inner.RunAsync(request, ct);
        }
    }

    [Fact]
    public async Task Eval_deletes_the_sessions_of_its_agent_runs_when_it_ends_and_leaves_others()
    {
        using var repo = await EvalTestProject.CreateAsync();
        using var temp = new TempFolder();
        var slug = Directory.CreateDirectory(temp.Combine("claude", "projects", "slug")).FullName;
        var foreign = Guid.NewGuid().ToString();
        File.WriteAllText(Path.Combine(slug, foreign + ".jsonl"), "x");
        var runner = new SessionWritingRunner(EvalTestProject.ScriptedRunner(), slug);
        var context = Context(repo, runner) with { ClaudeConfigFolder = temp.Combine("claude") };

        var exit = await CliApp.RunAsync(["eval", "--case", "e01-add", "--runs", "1", "--project", repo.Root], context);

        Assert.Equal(0, exit);
        Assert.NotEmpty(runner.Ids);
        Assert.All(runner.Ids, id =>
        {
            Assert.False(File.Exists(Path.Combine(slug, id + ".jsonl")));
            Assert.False(Directory.Exists(Path.Combine(slug, id)));
        });
        Assert.True(File.Exists(Path.Combine(slug, foreign + ".jsonl")));
    }

    [Fact]
    public async Task Eval_of_one_case_uses_the_case_option()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var runner = EvalTestProject.ScriptedRunner();
        var context = Context(repo, runner);

        var exit = await CliApp.RunAsync(["eval", "--case", "e02-ask", "--runs", "2", "--project", repo.Root], context);

        Assert.Equal(0, exit);
        Assert.Equal(2, runner.Requests.Count);
        Assert.All(runner.Requests, r => Assert.Equal(AgentRole.Triage, r.Role));
        Assert.Contains("e02-ask", context.Out.ToString());
    }

    [Fact]
    public async Task Eval_exits_1_when_it_stops_on_an_infrastructure_error()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var runner = EvalTestProject.ScriptedRunner(_ => new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "Claude AI usage limit reached|1764000000"));
        var context = Context(repo, runner);

        var exit = await CliApp.RunAsync(["eval", "--project", repo.Root], context);

        Assert.Equal(1, exit);
        Assert.Single(runner.Requests);
        Assert.Contains("Stopped early", context.Out.ToString());
        Assert.Contains("usage limit", context.Out.ToString());
    }

    [Theory]
    [InlineData("--case", "nope")]
    [InlineData("--runs", "0")]
    [InlineData("--runs", "abc")]
    public async Task Bad_options_are_usage_errors(string option, string value)
    {
        using var repo = await EvalTestProject.CreateAsync();
        var context = Context(repo, EvalTestProject.ScriptedRunner());

        var exit = await CliApp.RunAsync(["eval", option, value, "--project", repo.Root], context);

        Assert.Equal(2, exit);
    }

    [Fact]
    public async Task Broken_cases_stop_the_eval_before_any_run()
    {
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            [".autopilot/evals/x01-bad/case.json"] = """{ "workItem": "404", "expect": { "triage": "agent-ready", "outcome": ["rejected"] } }""",
        });
        var runner = EvalTestProject.ScriptedRunner();
        var context = Context(repo, runner);

        var exit = await CliApp.RunAsync(["eval", "--project", repo.Root], context);
        var onlyGood = await CliApp.RunAsync(["eval", "--case", "e02-ask", "--runs", "1", "--project", repo.Root], Context(repo, runner));

        Assert.Equal(1, exit);
        Assert.Contains("x01-bad: Work item \"404\" is unknown", context.Error.ToString());
        Assert.Equal(0, onlyGood);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task Baseline_adds_a_section_and_does_not_change_the_exit_code()
    {
        using var repo = await EvalTestProject.CreateAsync();
        using var temp = new TempFolder();
        var baselinePath = temp.Combine("report.json");
        await File.WriteAllTextAsync(baselinePath, """{ "cases": [ { "id": "e01-add", "split": "tune", "passRate": 0.0 }, { "id": "gone", "split": "holdout", "passRate": 1.0 } ] }""");

        var plain = Context(repo, EvalTestProject.ScriptedRunner());
        var plainExit = await CliApp.RunAsync(["eval", "--case", "e01-add", "--runs", "1", "--project", repo.Root], plain);
        var withBaseline = Context(repo, EvalTestProject.ScriptedRunner());
        var exit = await CliApp.RunAsync(["eval", "--case", "e01-add", "--runs", "1", "--baseline", baselinePath, "--project", repo.Root], withBaseline);

        Assert.Equal(0, plainExit);
        Assert.Equal(plainExit, exit);
        var folder = Directory.GetDirectories(Path.Combine(repo.Root, ".autopilot", "out", "evals")).OrderBy(d => d, StringComparer.Ordinal).Last();
        var markdown = File.ReadAllText(Path.Combine(folder, "report.md"));
        Assert.Contains("## Baseline", markdown);
        Assert.Contains("| e01-add | tune | 0% | 100% | +100 points |", markdown);
        Assert.Contains("missing from this run: gone", markdown);
        Assert.Contains("Holdout: not better than baseline", markdown);

        var stopped = Context(repo, EvalTestProject.ScriptedRunner(_ => new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "Claude AI usage limit reached|1764000000")));
        var stoppedExit = await CliApp.RunAsync(["eval", "--baseline", baselinePath, "--project", repo.Root], stopped);
        Assert.Equal(1, stoppedExit);
    }

    [Fact]
    public async Task An_unreadable_baseline_is_a_usage_error()
    {
        using var repo = await EvalTestProject.CreateAsync();
        var runner = EvalTestProject.ScriptedRunner();

        var exit = await CliApp.RunAsync(["eval", "--baseline", Path.Combine(repo.Root, "nope.json"), "--project", repo.Root], Context(repo, runner));

        Assert.Equal(2, exit);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task A_case_with_an_unknown_split_stops_the_eval_before_any_run()
    {
        using var repo = await EvalTestProject.CreateAsync(new Dictionary<string, string>
        {
            [".autopilot/evals/x03-split/case.json"] = """{ "workItem": "001", "split": "other", "expect": { "triage": "agent-ready", "outcome": ["rejected"] } }""",
        });
        var runner = EvalTestProject.ScriptedRunner();
        var context = Context(repo, runner);

        var exit = await CliApp.RunAsync(["eval", "--project", repo.Root], context);

        Assert.Equal(1, exit);
        Assert.Contains("x03-split: \"split\" is \"other\"", context.Error.ToString());
        Assert.Empty(runner.Requests);
    }
}
