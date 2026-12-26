using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Investigate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0133: investigate tasks. Recognition, the report, the three outcomes, and the read-only rule.</summary>
public sealed class InvestigateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private GitClient _git = null!;
    private string Root => Path.Combine(_dir, "repo");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        for (var attempt = 1; attempt <= 5 && Directory.Exists(_dir); attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(_dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(200 * attempt); // pause-allowed: retry while Windows lets go of a temporary folder
            }
        }
    }

    private static AgentRunResult Answer(object structured) =>
        new(true, "done", JsonSerializer.SerializeToElement(structured), 3, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

    private static AgentRunResult TriageQuestion(string kind = "investigate", string label = "needs-human") => Answer(new
    {
        label, kind, reason = "Do we still call the external prices API?", acceptanceCriteria = Array.Empty<string>(), risk = "low",
    });

    private static object Report(string outcome = "agent-ready", string brief = "Remove the dead client in src/Prices.", string[]? criteria = null) => new
    {
        answer = "No, the client is not called any more.",
        evidence = new[] { "src/Prices/Client.cs:10 - no caller", "git log: last use removed in an earlier commit" },
        scope = "One class, no endpoints",
        solutionOptions = new[] { "Delete the client", "Keep it" },
        draftReply = "We no longer call it.",
        outcome,
        question = "Delete the client?",
        decisionOptions = new[] { "Yes", "No" },
        recommended = 1,
        closeReason = "Nothing to change.",
        brief,
        acceptanceCriteria = criteria ?? ["The client is gone and the build passes"],
        writePaths = new[] { "src/Prices/**" },
        risk = "low",
        unavailable = Array.Empty<string>(),
    };

    private sealed class Agent(Func<AgentRunRequest, AgentRunResult> respond) : IAgentRunner
    {
        public List<AgentRunRequest> Requests { get; } = [];

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    private async Task GitAsync(params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, Root);
        Assert.True(result.Succeeded, result.Output);
    }

    private async Task InitAsync()
    {
        Directory.CreateDirectory(Path.Combine(Root, ".autopilot", "tasks"));
        _git = new GitClient(Root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(args);
        }

        File.WriteAllText(Path.Combine(Root, ".gitignore"), ".autopilot/out/\n");
        File.WriteAllText(Path.Combine(Root, ".autopilot", "tasks", "001-a.md"), "# Is the prices API still used?\nCheck whether we still call the external prices API.\n");
        Directory.CreateDirectory(Path.Combine(Root, "src"));
        File.WriteAllText(Path.Combine(Root, "src", "shared.txt"), "base\n");
        await _git.CommitAllAsync(Root, "initial");
    }

    private AutopilotPipeline Pipeline(Agent agent, AutopilotConfig? config = null) => new(new AutopilotPipelineOptions
    {
        ProjectRoot = Root,
        Config = config ?? new AutopilotConfig { WritablePaths = ["src/**"], Commands = new CommandsConfig { Build = "build", Test = "test" } },
        WorkItems = new LocalWorkItemSource(Root),
        Runner = agent,
        Publisher = new LocalPublisher(Root),
        Git = _git,
        Facts = new PassingFacts(),
        WorktreeRoot = Path.Combine(_dir, "wt"),
        EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        RunSliceCommand = (_, _, _) => Task.FromResult(new SliceCommandResult(true, "ok")),
        Log = new StringWriter(),
    });

    // ---- recognition ----

    [Fact]
    public void Triage_reads_the_kind_and_holds_a_question_as_needs_human_without_criteria()
    {
        // The model said agent-ready with criteria for a question: code makes it needs-human, so nothing is run as a change.
        var run = Answer(new { label = "agent-ready", kind = "investigate", reason = "Is it used?", acceptanceCriteria = new[] { "x" }, risk = "low", writePaths = new[] { "src/**" } });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));

        Assert.Equal(TaskKind.Investigate, triage!.Kind);
        Assert.Equal(TriageLabel.NeedsHuman, triage.Label);
        Assert.Empty(triage.AcceptanceCriteria);
        Assert.Empty(triage.WritePaths!);
    }

    [Fact]
    public void Triage_without_a_kind_is_a_change_as_before()
    {
        var run = Answer(new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low" });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));

        Assert.Equal(TaskKind.Change, triage!.Kind);
        Assert.Equal(TriageLabel.AgentReady, triage.Label);
    }

    [Fact]
    public void The_triage_schema_and_prompt_name_the_kind()
    {
        Assert.Contains("\"kind\"", PromptLibrary.OutputSchema(AgentRole.Triage), StringComparison.Ordinal);
        Assert.Contains("investigate", PromptLibrary.SystemPrompt(AgentRole.Triage), StringComparison.Ordinal);
    }

    // ---- the report ----

    [Fact]
    public void A_report_is_read_with_all_its_parts()
    {
        Assert.True(InvestigationReport.TryParse(JsonSerializer.SerializeToElement(Report()), out var report, out _));

        Assert.Equal(InvestigationOutcome.AgentReady, report!.Outcome);
        Assert.Equal(2, report.Evidence.Count);
        Assert.Equal("We no longer call it.", report.DraftReply);
        var text = report.ToMarkdown();
        Assert.Contains("## Answer", text, StringComparison.Ordinal);
        Assert.Contains("## Evidence", text, StringComparison.Ordinal);
        Assert.Contains("## Draft reply to the author", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_outcome_or_no_answer_is_refused()
    {
        Assert.False(InvestigationReport.TryParse(JsonSerializer.SerializeToElement(Report("maybe")), out _, out var error));
        Assert.Contains("maybe", error, StringComparison.Ordinal);
        Assert.False(InvestigationReport.TryParse(null, out _, out _));
    }

    [Fact]
    public void An_agent_ready_report_without_a_brief_or_criteria_goes_to_a_person()
    {
        Assert.True(InvestigationReport.TryParse(JsonSerializer.SerializeToElement(Report(criteria: [])), out var report, out _));

        Assert.Equal(InvestigationOutcome.NeedsHuman, report!.Outcome);
        Assert.NotEmpty(report.Question);
    }

    // ---- state transitions ----

    [Fact]
    public void A_needs_human_outcome_keeps_the_question_with_its_options()
    {
        InvestigationReport.TryParse(JsonSerializer.SerializeToElement(Report("needs-human")), out var report, out _);

        var triage = InvestigationTransitions.Apply(report!);

        Assert.Equal(TriageLabel.NeedsHuman, triage.Label);
        Assert.Equal(TaskKind.Change, triage.Kind);
        Assert.Equal("Delete the client?", triage.Reason);
        Assert.Equal(["Yes", "No"], triage.Options);
        Assert.Equal(1, triage.Recommended);
    }

    [Fact]
    public void A_close_outcome_offers_a_recommended_close_and_never_closes_by_itself()
    {
        InvestigationReport.TryParse(JsonSerializer.SerializeToElement(Report("close")), out var report, out _);

        var triage = InvestigationTransitions.Apply(report!);

        Assert.Equal(TriageLabel.NeedsHuman, triage.Label);
        Assert.Equal(InvestigationTransitions.CloseOption, triage.Options![0]);
        Assert.Equal(OptionAction.Close, OptionAction.For(triage.OptionActions, 0));
        Assert.Equal(1, triage.Recommended);
    }

    [Fact]
    public void An_agent_ready_outcome_carries_the_criteria_and_write_paths()
    {
        InvestigationReport.TryParse(JsonSerializer.SerializeToElement(Report()), out var report, out _);

        var triage = InvestigationTransitions.Apply(report!);

        Assert.Equal(TriageLabel.AgentReady, triage.Label);
        Assert.Equal(["The client is gone and the build passes"], triage.AcceptanceCriteria);
        Assert.Equal(["src/Prices/**"], triage.WritePaths);
    }

    [Theory]
    [InlineData(true, TaskKind.Investigate, null, "h1", true)]
    [InlineData(true, TaskKind.Investigate, "h0", "h1", true)]
    [InlineData(true, TaskKind.Investigate, "h1", "h1", false)]
    [InlineData(true, TaskKind.Change, null, "h1", false)]
    [InlineData(false, TaskKind.Investigate, null, "h1", false)]
    public void An_investigation_is_due_once_per_text(bool enabled, TaskKind kind, string? reportHash, string textHash, bool due) =>
        Assert.Equal(due, InvestigationTransitions.IsDue(enabled, kind, reportHash, textHash));

    [Fact]
    public void The_brief_reaches_the_implementer_but_does_not_make_the_triage_stale()
    {
        var item = new WorkItem("1", "T", "Is it used?", []);
        InvestigationReport.TryParse(JsonSerializer.SerializeToElement(Report()), out var report, out _);
        var record = new InvestigationStore.Record("1", DateTimeOffset.UtcNow, TriageStore.TextHash(item), report!);

        var withBrief = InvestigationStore.WithBrief(item, record);

        Assert.Contains("Remove the dead client", withBrief.Body, StringComparison.Ordinal);
        Assert.Equal(TriageStore.TextHash(item), TriageStore.TextHash(withBrief));
        Assert.Same(withBrief, InvestigationStore.WithBrief(withBrief, record));
    }

    // ---- the read-only rule ----

    [Fact]
    public void The_investigation_role_has_no_write_tool_whatever_the_project_says()
    {
        var access = new InvestigateAccess(new Dictionary<string, McpServerSpec>(), ["mcp__logs__search"], []);
        var configured = new RoleConfig { AllowedTools = ["Read", "Edit", "Write", "MultiEdit", "NotebookEdit", "mcp__other__any", "Bash"] };

        var role = access.Role(configured, new InvestigateConfig { TimeoutMinutes = 7, MaxToolCalls = 11 });

        Assert.DoesNotContain(role.AllowedTools, t => t is "Edit" or "Write" or "MultiEdit" or "NotebookEdit");
        Assert.Contains("mcp__logs__search", role.AllowedTools);
        Assert.DoesNotContain("mcp__other__any", role.AllowedTools);
        Assert.False(role.CanChangeFiles);
        Assert.Equal(7, role.TimeoutMinutes);
        Assert.Equal(11, role.MaxToolCalls);
    }

    [Fact]
    public void Only_the_listed_tools_of_servers_the_project_file_has_are_allowed()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, ".mcp.json"), """{ "mcpServers": { "logs": { "command": "logs-server", "args": ["--ro"] }, "db": { "command": "db-server" } } }""");
        var config = new InvestigateConfig
        {
            Mcp = new Dictionary<string, IReadOnlyList<string>> { ["logs"] = ["search", "get"], ["tracker"] = ["read"] },
        };

        var access = InvestigateAccess.Resolve(config, Root);

        Assert.Equal(["mcp__logs__search", "mcp__logs__get"], access.Tools);
        Assert.Equal(["logs"], access.Servers.Keys);
        Assert.Equal(["tracker"], access.Missing);
        Assert.Contains("tracker", access.PromptSection(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_mcp_setting_wins_over_investigate_mcp_a_missing_server_is_skipped_and_the_run_folder_records_it()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, ".mcp.json"), """{ "mcpServers": { "logs": { "command": "logs-server" }, "db": { "command": "db-server" } } }""");
        var older = new Dictionary<string, IReadOnlyList<string>> { ["db"] = ["query"] };
        IReadOnlyList<McpServerAccess> mcp =
        [
            new() { Server = "logs", Tools = new Dictionary<string, IReadOnlyList<string>> { ["investigate"] = ["search"], ["build"] = ["other"] } },
            new() { Server = "gone", Tools = new Dictionary<string, IReadOnlyList<string>> { ["investigate"] = ["x"] } },
        ];

        var both = Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(mcp, "investigate", Root, older);
        var onlyOlder = Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(null, "investigate", Root, older);
        var otherStep = Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(mcp, "review", Root, older);

        Assert.Equal(["mcp__logs__search"], both.Tools);
        Assert.Equal(["logs"], both.Servers.Keys);
        Assert.Equal(["gone"], both.Missing);
        Assert.Equal(["mcp__db__query"], onlyOlder.Tools);
        Assert.True(otherStep.IsEmpty);

        var run = Path.Combine(_dir, "run");
        both.Write(run, "investigate");
        Assert.Equal("MCP logs: search; not in .mcp.json: gone", Autopilot.Core.Mcp.ProjectMcpAccess.Summary(run));
        Assert.Null(Autopilot.Core.Mcp.ProjectMcpAccess.Summary(Path.Combine(_dir, "nothing")));
        otherStep.Write(Path.Combine(_dir, "empty"), "review");
        Assert.False(Directory.Exists(Path.Combine(_dir, "empty")));
    }

    [Fact]
    public void The_env_block_of_a_listed_server_is_read_and_only_its_names_reach_mcp_access_json()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, ".mcp.json"),
            """{ "mcpServers": { "db": { "command": "npx", "args": ["x"], "env": { "DB_MCP_CONNECTION_STRING": "${DB_MCP_CONNECTION_STRING}", "USER": "${OTHER_USER}", "K": "literal-secret-value" } }, "logs": { "command": "l" } } }""");
        var wanted = new Dictionary<string, IReadOnlyList<string>> { ["db"] = ["query"], ["logs"] = ["search"] };

        var access = Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(wanted, Root);

        Assert.Equal("${DB_MCP_CONNECTION_STRING}", access.Servers["db"].Env!["DB_MCP_CONNECTION_STRING"]);
        Assert.Equal("${OTHER_USER}", access.Servers["db"].Env!["USER"]);
        Assert.Null(access.Servers["logs"].Env);

        var run = Path.Combine(_dir, "envrun");
        access.Write(run, "investigate");
        var text = File.ReadAllText(Path.Combine(run, "mcp-access.json"));
        Assert.DoesNotContain("literal-secret-value", text, StringComparison.Ordinal);
        Assert.DoesNotContain("${", text, StringComparison.Ordinal);
        Assert.Equal("MCP db: query (env: DB_MCP_CONNECTION_STRING, K, USER); logs: search", Autopilot.Core.Mcp.ProjectMcpAccess.Summary(run));
    }

    [Fact]
    public void A_project_mcp_json_outside_the_repository_is_read_first_wins_by_name_resolves_paths_and_is_recorded_by_name()
    {
        var project = Path.Combine(_dir, "ws", "projects", "p");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(Root, ".mcp.json"), """{ "mcpServers": { "logs": { "command": "repo-logs" }, "db": { "command": "repo-db" } } }""");
        var wanted = new Dictionary<string, IReadOnlyList<string>> { ["kb"] = ["search"], ["logs"] = ["get"], ["db"] = ["query"], ["gone"] = ["x"] };
        var before = Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(wanted, Root);
        var beforeRun = Path.Combine(_dir, "before");
        before.Write(beforeRun, "build");

        // No local file in the project folder: the same servers, tools, missing list and file as without the argument.
        var none = Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(wanted, Root, project);
        var noneRun = Path.Combine(_dir, "none");
        none.Write(noneRun, "build");
        Assert.Equal(before.Tools, none.Tools);
        Assert.Equal(before.Missing, none.Missing);
        Assert.Equal(before.Servers.Keys.Order(), none.Servers.Keys.Order());
        Assert.Equal(File.ReadAllText(Path.Combine(beforeRun, "mcp-access.json")), File.ReadAllText(Path.Combine(noneRun, "mcp-access.json")));
        Assert.DoesNotContain("source", File.ReadAllText(Path.Combine(noneRun, "mcp-access.json")), StringComparison.Ordinal);

        // A relative path of the project's file must name something next to it.
        Directory.CreateDirectory(Path.Combine(project, "tools"));
        Directory.CreateDirectory(Path.Combine(project, "data"));
        Directory.CreateDirectory(Path.Combine(_dir, "ws", "projects", "up"));
        File.WriteAllText(Path.Combine(project, "tools", "kb-server"), string.Empty);
        File.WriteAllText(Path.Combine(project, ".mcp.json"),
            """{ "mcpServers": { "kb": { "command": "tools/kb-server", "args": ["./data", "-y", "@scope/pkg", "../up"], "env": { "KB_TOKEN": "local-secret-value" } }, "logs": { "command": "local-logs" } } }""");
        var access = Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(wanted, Root, project);

        Assert.Equal(["mcp__kb__search", "mcp__logs__get", "mcp__db__query"], access.Tools);
        Assert.Equal(["gone"], access.Missing);
        Assert.Equal("local-logs", access.Servers["logs"].Command);
        Assert.Equal("repo-db", access.Servers["db"].Command);
        var kb = access.Servers["kb"];
        Assert.Equal(Path.GetFullPath(Path.Combine(project, "tools", "kb-server")), kb.Command);
        Assert.Equal([Path.GetFullPath(Path.Combine(project, "data")), "-y", "@scope/pkg", Path.GetFullPath(Path.Combine(_dir, "ws", "projects", "up"))], kb.Args);
        Assert.True(access.Sources!["logs"].OverridesRepository);
        Assert.False(access.Sources["kb"].OverridesRepository);
        Assert.Equal(Autopilot.Core.Mcp.ProjectMcpFiles.RepositoryKind, access.Sources["db"].Kind);

        var run = Path.Combine(_dir, "localrun");
        access.Write(run, "build");
        var text = File.ReadAllText(Path.Combine(run, "mcp-access.json"));
        Assert.DoesNotContain("local-secret-value", text, StringComparison.Ordinal);
        Assert.Contains("KB_TOKEN", text, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(text);
        var sources = doc.RootElement.GetProperty("servers").EnumerateArray().ToDictionary(s => s.GetProperty("server").GetString()!, s => s.GetProperty("source").GetString());
        Assert.Equal("project", sources["kb"]);
        Assert.Equal("project", sources["logs"]);
        Assert.Equal("repository", sources["db"]);

        // A .mcp.json an agent made in the repository or the worktree never counts as the project's file, and nor does a null folder.
        File.Delete(Path.Combine(project, ".mcp.json"));
        var inRepository = Path.Combine(Root, ".autopilot");
        Directory.CreateDirectory(inRepository);
        File.WriteAllText(Path.Combine(inRepository, ".mcp.json"), """{ "mcpServers": { "kb": { "command": "planted" } } }""");
        Assert.Null(Autopilot.Core.Mcp.ProjectMcpFiles.LocalFile(Root, inRepository));
        Assert.Null(Autopilot.Core.Mcp.ProjectMcpFiles.LocalFile(Root, null));
        Assert.DoesNotContain("kb", Autopilot.Core.Mcp.ProjectMcpAccess.Resolve(wanted, Root, inRepository).Servers.Keys);
    }

    [Fact]
    public void The_settings_refuse_a_server_without_tools_and_a_wildcard()
    {
        var config = new AutopilotConfig
        {
            Investigate = new InvestigateConfig
            {
                Mcp = new Dictionary<string, IReadOnlyList<string>> { ["logs"] = [], ["db"] = ["*"] },
                MaxCostUsd = 0,
            },
        };

        var problems = ConfigLoader.Validate(config);

        Assert.Contains(problems, p => p.StartsWith("investigate.mcp.logs lists no tool", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("investigate.mcp.db has a tool", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("investigate.maxCostUsd", StringComparison.Ordinal));
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig()));
    }

    [Fact]
    public void The_defaults_are_on_with_a_time_and_call_limit_and_no_tool()
    {
        var setting = new AutopilotConfig().Investigate;

        Assert.True(setting.Enabled);
        Assert.Empty(setting.Mcp);
        Assert.Equal(InvestigateConfig.DefaultTimeoutMinutes, setting.TimeoutMinutes);
        Assert.Null(setting.MaxCostUsd);
        Assert.False(RoleConfig.InvestigateDefault.CanChangeFiles);
    }

    // ---- the pipeline ----

    [Fact]
    public async Task Triage_of_a_question_investigates_it_and_an_agent_ready_outcome_reaches_the_implementer()
    {
        await InitAsync();
        var agent = new Agent(r => r.Role switch
        {
            AgentRole.Triage => TriageQuestion(),
            AgentRole.Investigate => Answer(Report()),
            AgentRole.Implementer => Answer(new { summary = "s", testsThatProveIt = new[] { "t" }, doubts = Array.Empty<string>() }),
            _ => Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
        });
        var pipeline = Pipeline(agent);

        var results = await pipeline.TriageAsync("001", CancellationToken.None);

        Assert.Equal(TriageLabel.AgentReady, results[0].Triage!.Label);
        var investigate = Assert.Single(agent.Requests, r => r.Role == AgentRole.Investigate);
        Assert.DoesNotContain(investigate.RoleConfig.AllowedTools, t => t is "Edit" or "Write");
        Assert.Empty(investigate.WritablePaths);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(Root, "001"), InvestigationStore.MarkdownName)));
        var stored = await new TriageStore(Root).LoadAsync("001", CancellationToken.None);
        Assert.Equal(TriageLabel.AgentReady, stored!.Label);

        await pipeline.ImplementAsync("001", CancellationToken.None);
        var implementer = Assert.Single(agent.Requests, r => r.Role == AgentRole.Implementer);
        Assert.Contains("Remove the dead client", implementer.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_question_is_investigated_once_for_the_same_text()
    {
        await InitAsync();
        var agent = new Agent(r => r.Role == AgentRole.Triage ? TriageQuestion() : Answer(Report("needs-human")));
        var pipeline = Pipeline(agent);

        await pipeline.TriageAsync("001", CancellationToken.None);
        var second = await pipeline.TriageAsync("001", CancellationToken.None);

        Assert.Single(agent.Requests, r => r.Role == AgentRole.Investigate);
        Assert.Equal(TriageLabel.NeedsHuman, second[0].Triage!.Label);
    }

    [Fact]
    public async Task An_investigation_that_changes_a_file_fails_and_the_file_is_reverted()
    {
        await InitAsync();
        string? worktree = null;
        var agent = new Agent(r =>
        {
            if (r.Role == AgentRole.Triage)
            {
                return TriageQuestion();
            }

            worktree = r.WorkingDirectory;
            File.WriteAllText(Path.Combine(r.WorkingDirectory, "src", "shared.txt"), "changed\n");
            return Answer(Report());
        });
        var pipeline = Pipeline(agent);

        var results = await pipeline.TriageAsync("001", CancellationToken.None);

        // The question stays as triage left it; nothing was stored as a report.
        Assert.Equal(TaskKind.Investigate, results[0].Triage!.Kind);
        Assert.False(File.Exists(InvestigationStore.JsonPath(Root, "001")));
        var direct = await pipeline.InvestigateAsync("001", CancellationToken.None);
        Assert.False(direct.Succeeded);
        Assert.Contains("changed files", direct.Error, StringComparison.Ordinal);
        Assert.NotNull(worktree);
        Assert.Equal("base\n", File.ReadAllText(Path.Combine(Root, "src", "shared.txt")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task A_project_with_investigations_off_leaves_the_question_for_a_person()
    {
        await InitAsync();
        var agent = new Agent(r => r.Role == AgentRole.Triage ? TriageQuestion() : Answer(Report()));
        var pipeline = Pipeline(agent, new AutopilotConfig { Investigate = new InvestigateConfig { Enabled = false } });

        var results = await pipeline.TriageAsync("001", CancellationToken.None);
        var direct = await pipeline.InvestigateAsync("001", CancellationToken.None);

        Assert.DoesNotContain(agent.Requests, r => r.Role == AgentRole.Investigate);
        Assert.Equal(TriageLabel.NeedsHuman, results[0].Triage!.Label);
        Assert.False(direct.Succeeded);
        Assert.Contains("turned off", direct.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_investigate_command_can_run_for_a_task_triage_called_a_change()
    {
        await InitAsync();
        var agent = new Agent(r => r.Role == AgentRole.Triage ? TriageQuestion("change", "needs-human") : Answer(Report("close")));
        var pipeline = Pipeline(agent);
        await pipeline.TriageAsync("001", CancellationToken.None);

        var result = await pipeline.InvestigateAsync("001", CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(InvestigationTransitions.CloseOption, result.Triage!.Options![0]);
    }
}
