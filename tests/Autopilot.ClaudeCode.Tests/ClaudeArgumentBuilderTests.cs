using Autopilot.Core.Config;

namespace Autopilot.ClaudeCode.Tests;

public class ClaudeArgumentBuilderTests
{
    private static readonly ClaudeRunFiles Files = ClaudeRunFiles.For(Path.Combine(Path.GetTempPath(), "run"));

    private static IReadOnlyList<string> Build(RoleConfig? role = null, string? schema = null, ClaudeCodeRunnerOptions? options = null, string systemPrompt = "sys") =>
        ClaudeArgumentBuilder.Build(TestData.Request(role, schema, systemPrompt), Files, options ?? TestData.Options());

    private static string? ValueOf(IReadOnlyList<string> args, string flag)
    {
        int i = args.ToList().IndexOf(flag);
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
    }

    [Fact]
    public void Starts_with_print_mode_and_json_output()
    {
        var args = Build();
        Assert.Equal("-p", args[0]);
        Assert.Equal("json", ValueOf(args, "--output-format"));
    }

    [Fact]
    public void Prompt_is_not_on_the_command_line()
    {
        Assert.DoesNotContain("Do the task.", Build());
    }

    [Fact]
    public void Model_is_passed_when_set()
    {
        var args = Build(RoleConfig.ImplementerDefault with { Model = "haiku" });
        Assert.Equal("haiku", ValueOf(args, "--model"));
    }

    [Fact]
    public void Model_is_left_out_when_null()
    {
        Assert.DoesNotContain("--model", Build(RoleConfig.ImplementerDefault with { Model = null }));
    }

    [Fact]
    public void Options_model_and_effort_are_passed()
    {
        var args = Build(options: TestData.Options() with { Model = "opus", Effort = "high" });
        Assert.Equal("opus", ValueOf(args, "--model"));
        Assert.Equal("high", ValueOf(args, "--effort"));
    }

    [Fact]
    public void Options_model_overrides_the_role_model()
    {
        var args = Build(RoleConfig.ImplementerDefault with { Model = "haiku" }, options: TestData.Options() with { Model = "opus" });
        Assert.Equal("opus", ValueOf(args, "--model"));
        Assert.Equal(1, args.Count(a => a == "--model"));
    }

    [Fact]
    public void Request_model_and_effort_win_over_the_options()
    {
        var request = TestData.Request() with { Model = "sonnet", Effort = "low" };
        var args = ClaudeArgumentBuilder.Build(request, Files, TestData.Options() with { Model = "opus", Effort = "high" });
        Assert.Equal("sonnet", ValueOf(args, "--model"));
        Assert.Equal("low", ValueOf(args, "--effort"));
    }

    [Fact]
    public void Options_model_and_effort_do_not_reach_other_roles()
    {
        var request = TestData.Request(RoleConfig.ReviewerDefault with { Model = "haiku" }) with { Role = AgentRole.Reviewer };
        var args = ClaudeArgumentBuilder.Build(request, Files, TestData.Options() with { Model = "opus", Effort = "high" });
        Assert.Equal("haiku", ValueOf(args, "--model"));
        Assert.DoesNotContain("--effort", args);
    }

    [Fact]
    public void Effort_is_left_out_when_not_set()
    {
        Assert.DoesNotContain("--effort", Build());
    }

    [Fact]
    public void System_prompt_goes_through_a_file()
    {
        var args = Build();
        Assert.Equal(Files.SystemPromptFile, ValueOf(args, "--append-system-prompt-file"));
        Assert.DoesNotContain("sys", args);
        Assert.DoesNotContain("--system-prompt", args);
    }

    [Fact]
    public void Empty_system_prompt_adds_no_flag()
    {
        Assert.DoesNotContain("--append-system-prompt-file", Build(systemPrompt: ""));
    }

    [Fact]
    public void Role_tools_are_allowed_and_are_the_only_built_ins()
    {
        var args = Build(RoleConfig.TriageDefault);
        Assert.Equal("Read,Grep,Glob", ValueOf(args, "--allowedTools"));
        Assert.Equal("Read,Grep,Glob", ValueOf(args, "--tools"));
    }

    [Fact]
    public void Mcp_tools_are_allowed_but_not_listed_as_built_ins()
    {
        var role = RoleConfig.TriageDefault with { AllowedTools = ["Read", "mcp__diag__query"] };
        var args = Build(role, options: TestData.Options(mcp: ["diag.json"]));
        Assert.Equal("Read,mcp__diag__query", ValueOf(args, "--allowedTools"));
        Assert.Equal("Read", ValueOf(args, "--tools"));
    }

    [Fact]
    public void No_tools_gives_an_empty_tools_list_and_no_allowed_flag()
    {
        var args = Build(RoleConfig.TriageDefault with { AllowedTools = [] });
        Assert.Equal(string.Empty, ValueOf(args, "--tools"));
        Assert.DoesNotContain("--allowedTools", args);
    }

    [Fact]
    public void Risky_tools_that_are_not_allowed_are_disallowed()
    {
        string disallowed = ValueOf(Build(), "--disallowedTools")!;
        foreach (string tool in new[] { "WebFetch", "WebSearch", "Task", "Agent", "NotebookEdit" })
        {
            Assert.Contains(tool, disallowed.Split(','));
        }
    }

    [Fact]
    public void A_risky_tool_the_role_allows_is_not_disallowed()
    {
        var role = RoleConfig.TriageDefault with { AllowedTools = ["Read", "WebFetch"] };
        string disallowed = ValueOf(Build(role), "--disallowedTools")!;
        Assert.DoesNotContain("WebFetch", disallowed.Split(','));
        Assert.Contains("WebSearch", disallowed.Split(','));
    }

    [Fact]
    public void Without_mcp_files_all_mcp_tools_are_disallowed()
    {
        Assert.Contains("mcp__*", ValueOf(Build(), "--disallowedTools")!.Split(','));
    }

    [Fact]
    public void With_mcp_files_they_follow_the_run_config()
    {
        var args = Build(options: TestData.Options(mcp: ["a.json", "b.json"])).ToList();
        int i = args.IndexOf("--mcp-config");
        Assert.Equal([Files.McpConfigFile, "a.json", "b.json"], args.Skip(i + 1).Take(3));
        Assert.DoesNotContain("mcp__*", ValueOf(args, "--disallowedTools")!.Split(','));
    }

    [Fact]
    public void Isolation_flags_are_present()
    {
        var args = Build();
        Assert.Equal("dontAsk", ValueOf(args, "--permission-mode"));
        Assert.Equal(Files.SettingsFile, ValueOf(args, "--settings"));
        Assert.Equal(string.Empty, ValueOf(args, "--setting-sources"));
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal(Files.McpConfigFile, ValueOf(args, "--mcp-config"));
        Assert.DoesNotContain("--dangerously-skip-permissions", args);
        Assert.DoesNotContain("--bare", args);
    }

    public static TheoryData<AgentRole> Roles() => new(Enum.GetValues<AgentRole>());

    /// <summary>ADR 0287: every role (triage, implementer, reviewer, the master, scheduled and KB runs use the same builder) starts a new, persisted session, so ADR 0221's id match holds.</summary>
    [Theory]
    [MemberData(nameof(Roles))]
    public void A_run_without_a_session_starts_a_new_persisted_session_for_every_role(AgentRole role)
    {
        var request = TestData.Request() with { Role = role, SessionId = null };

        var first = ClaudeArgumentBuilder.Build(request, Files, TestData.Options());
        var second = ClaudeArgumentBuilder.Build(request, Files, TestData.Options());

        Assert.DoesNotContain("--no-session-persistence", first);
        Assert.DoesNotContain("--resume", first);
        Assert.True(Guid.TryParse(ValueOf(first, "--session-id"), out _));
        Assert.NotEqual(ValueOf(first, "--session-id"), ValueOf(second, "--session-id"));
    }

    [Theory]
    [InlineData(false, "--session-id", "--resume")]
    [InlineData(true, "--resume", "--session-id")]
    public void A_session_id_is_kept_on_disk_and_resumed_only_when_asked(bool resume, string flag, string absent)
    {
        var request = TestData.Request() with { SessionId = "0f8fad5b-d9cb-469f-a165-70867728950e", ResumeSession = resume };
        var args = ClaudeArgumentBuilder.Build(request, Files, TestData.Options());

        Assert.Equal(request.SessionId, ValueOf(args, flag));
        Assert.DoesNotContain(absent, args);
        Assert.DoesNotContain("--no-session-persistence", args);
        Assert.Equal(Files.SettingsFile, ValueOf(args, "--settings"));
        Assert.Equal("dontAsk", ValueOf(args, "--permission-mode"));
    }

    [Fact]
    public void Schema_is_passed_when_present()
    {
        const string schema = "{\"type\":\"object\"}";
        Assert.Equal(schema, ValueOf(Build(schema: schema), "--json-schema"));
    }

    [Fact]
    public void Schema_is_left_out_when_absent()
    {
        Assert.DoesNotContain("--json-schema", Build(schema: null));
    }

    [Fact]
    public void Max_turns_only_when_configured()
    {
        Assert.DoesNotContain("--max-turns", Build());
        Assert.Equal("12", ValueOf(Build(options: TestData.Options(maxTurns: 12)), "--max-turns"));
    }

    [Fact]
    public void The_research_role_gets_the_web_tools_and_no_shell_or_editor()
    {
        var args = Build(RoleConfig.ResearchDefault);
        var tools = ValueOf(args, "--tools")!.Split(',');
        var disallowed = ValueOf(args, "--disallowedTools")!.Split(',');

        Assert.Contains("WebFetch", tools);
        Assert.Contains("WebSearch", tools);
        Assert.DoesNotContain("Bash", tools);
        Assert.DoesNotContain("Edit", tools);
        Assert.DoesNotContain("Write", tools);
        Assert.DoesNotContain("WebFetch", disallowed);
        Assert.DoesNotContain("WebSearch", disallowed);
        Assert.Contains("Task", disallowed);
    }
}
