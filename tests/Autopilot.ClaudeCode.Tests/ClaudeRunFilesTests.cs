using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;

namespace Autopilot.ClaudeCode.Tests;

public class ClaudeRunFilesTests : IDisposable
{
    private readonly string _dir = TestData.NewTempDirectory();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Settings_have_one_pre_tool_use_hook_for_all_tools()
    {
        string json = ClaudeRunFileWriter.BuildSettingsJson("hook --policy \"p\"", 30);
        using var doc = JsonDocument.Parse(json);

        var groups = doc.RootElement.GetProperty("hooks").GetProperty("PreToolUse");
        Assert.Equal(1, groups.GetArrayLength());
        var group = groups[0];
        Assert.Equal("*", group.GetProperty("matcher").GetString());
        var hook = Assert.Single(group.GetProperty("hooks").EnumerateArray());
        Assert.Equal("command", hook.GetProperty("type").GetString());
        Assert.Equal("hook --policy \"p\"", hook.GetProperty("command").GetString());
        Assert.Equal(30, hook.GetProperty("timeout").GetInt32());
        Assert.Single(doc.RootElement.EnumerateObject());

        // ADR 0299: every generated hook enforces the policy today, so each one blocks the call when it fails. A hook that only
        // records something would be added without this field; none exists yet.
        foreach (var events in doc.RootElement.GetProperty("hooks").EnumerateObject())
        {
            foreach (var each in events.Value.EnumerateArray().SelectMany(g => g.GetProperty("hooks").EnumerateArray()))
            {
                Assert.Equal("block", each.GetProperty("onFailure").GetString());
            }
        }
    }

    [Fact]
    public void Hook_command_appends_the_policy_with_forward_slashes()
    {
        string line = ClaudeRunFileWriter.BuildHookCommand("\"C:\\tools\\autopilot.exe\" hook pre-tool-use ", "C:\\runs\\1\\policy.json");
        Assert.Equal("\"C:\\tools\\autopilot.exe\" hook pre-tool-use --policy \"C:/runs/1/policy.json\"", line);
    }

    [Fact]
    public void Hook_command_rejects_quotes_in_the_path()
    {
        Assert.Throws<ArgumentException>(() => ClaudeRunFileWriter.BuildHookCommand("hook", "a\"b"));
    }

    [Fact]
    public void Write_creates_policy_settings_mcp_and_prompt_files()
    {
        string run = Path.Combine(_dir, "run");
        string wt = Path.Combine(_dir, "wt");
        var request = TestData.Request(workingDirectory: wt, runDirectory: run, systemPrompt: "rules");

        ClaudeRunFiles files = ClaudeRunFileWriter.Write(request, TestData.Options());

        var policy = PolicyJson.Deserialize(File.ReadAllText(files.PolicyFile));
        Assert.Equal(AgentRole.Implementer, policy.Role);
        Assert.Equal(Path.GetFullPath(wt), policy.WorktreeRoot);
        Assert.Equal(RoleConfig.ImplementerDefault.AllowedTools, policy.AllowedTools);
        Assert.Equal(RoleConfig.ImplementerDefault.AllowedCommands, policy.AllowedCommands);
        Assert.Equal(RoleConfig.ImplementerDefault.MaxToolCalls, policy.MaxToolCalls);
        Assert.Equal(["src/**", "tests/**"], policy.WritablePaths);
        Assert.Equal(MergeGate.ProtectedPaths, policy.ProtectedPaths); // the request names no extra paths
        Assert.Equal(Path.Combine(Path.GetFullPath(run), ClaudeRunFiles.CounterFileName), policy.CounterFile);

        string settings = File.ReadAllText(files.SettingsFile);
        Assert.Contains(files.PolicyFile.Replace('\\', '/'), settings.Replace("\\\"", "\""));

        using var mcp = JsonDocument.Parse(File.ReadAllText(files.McpConfigFile));
        Assert.Empty(mcp.RootElement.GetProperty("mcpServers").EnumerateObject());

        Assert.Equal("rules", File.ReadAllText(files.SystemPromptFile));
    }

    [Fact]
    public void The_run_mcp_json_expands_the_env_block_and_leaves_a_server_without_env_as_before()
    {
        var vars = new Dictionary<string, string> { ["OTHER_USER"] = "reader", ["DB"] = "conn" };
        var servers = new Dictionary<string, Autopilot.Core.McpServerSpec>
        {
            ["db"] = new("npx", ["-y", "x"], new Dictionary<string, string>
            {
                ["DB_MCP_CONNECTION_STRING"] = "${DB}",
                ["USER"] = "${OTHER_USER}",
                ["LITERAL"] = "as-is",
                ["WITH_DEFAULT"] = "${NOPE:-fallback}",
                ["UNSET"] = "${NOPE}",
                ["MIXED"] = "a-${DB}-${NOPE:-b}",
            }),
            ["plain"] = new("p", []),
        };

        using var doc = JsonDocument.Parse(ClaudeRunFileWriter.BuildMcpConfigJson(servers, n => vars.GetValueOrDefault(n)));
        var entries = doc.RootElement.GetProperty("mcpServers");
        var env = entries.GetProperty("db").GetProperty("env");

        Assert.Equal("conn", env.GetProperty("DB_MCP_CONNECTION_STRING").GetString());
        Assert.Equal("reader", env.GetProperty("USER").GetString());
        Assert.Equal("as-is", env.GetProperty("LITERAL").GetString());
        Assert.Equal("fallback", env.GetProperty("WITH_DEFAULT").GetString());
        Assert.Equal(string.Empty, env.GetProperty("UNSET").GetString()); // documented: unset without default is empty
        Assert.Equal("a-conn-b", env.GetProperty("MIXED").GetString());
        Assert.False(entries.GetProperty("plain").TryGetProperty("env", out _));
    }

    [Fact]
    public void A_listed_project_server_gets_the_run_variables_and_nothing_else_does()
    {
        const string title = "Fix \"quotes\", C:\\dir and Привіт 日本\r\nsecond\rthird\nfourth ${HOME}";
        var projectServers = new Dictionary<string, Autopilot.Core.McpServerSpec>
        {
            ["logs"] = new("npx", [], new Dictionary<string, string> { ["AUTOPILOT_STEP"] = "own-${S:-x}", ["KEEP"] = "k" }),
        };
        var context = new Autopilot.Core.Mcp.McpRunContext("42", title, "build", "3-implementer", "demo");
        var access = new Autopilot.Core.Mcp.ProjectMcpAccess(projectServers, ["mcp__logs__t"], []).WithContext(context);
        var all = new Dictionary<string, Autopilot.Core.McpServerSpec>(access.Servers) { ["diagnostics"] = new("diag", []) };

        using var doc = JsonDocument.Parse(ClaudeRunFileWriter.BuildMcpConfigJson(all, _ => null));
        var entries = doc.RootElement.GetProperty("mcpServers");
        var env = entries.GetProperty("logs").GetProperty("env");

        Assert.Equal("42", env.GetProperty("AUTOPILOT_TASK_ID").GetString());
        Assert.Equal("Fix \"quotes\", C:\\dir and Привіт 日本 second third fourth ${HOME}", env.GetProperty("AUTOPILOT_TASK_TITLE").GetString());
        Assert.Equal("own-x", env.GetProperty("AUTOPILOT_STEP").GetString()); // the server's own env block wins
        Assert.Equal("3-implementer", env.GetProperty("AUTOPILOT_RUN_ID").GetString());
        Assert.Equal("demo", env.GetProperty("AUTOPILOT_PROJECT").GetString());
        Assert.Equal("k", env.GetProperty("KEEP").GetString());
        Assert.False(entries.GetProperty("diagnostics").TryGetProperty("env", out _));

        // A run without a task leaves the task variables out; mcp-access.json names variables only.
        var noTask = new Autopilot.Core.Mcp.McpRunContext(null, null, "schedule", "9", "demo").Variables();
        Assert.Equal(["AUTOPILOT_PROJECT", "AUTOPILOT_RUN_ID", "AUTOPILOT_STEP"], noTask.Keys.Order(StringComparer.Ordinal));
        access.Write(_dir, "build");
        var written = File.ReadAllText(Path.Combine(_dir, Autopilot.Core.Mcp.ProjectMcpAccess.FileName));
        Assert.Contains("AUTOPILOT_TASK_TITLE", written);
        Assert.DoesNotContain("quotes", written);
        Assert.DoesNotContain("3-implementer", written);
    }

    [Fact]
    public void An_expanded_variable_is_not_added_to_the_claude_start_environment_and_the_policy_hides_the_mcp_json()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["DB_MCP_CONNECTION_STRING"] = "v", ["Path"] = "p" };
        ClaudeEnvironment.ApplyForRun(env);
        Assert.DoesNotContain("DB_MCP_CONNECTION_STRING", env.Keys);

        var files = ClaudeRunFiles.For(_dir);
        Assert.Equal([Path.GetFullPath(files.McpConfigFile)], ClaudeRunFileWriter.BuildPolicy(TestData.Request(), files).HiddenFiles);
    }

    [Fact]
    public void Write_resets_the_call_counter()
    {
        string run = Path.Combine(_dir, "run");
        Directory.CreateDirectory(run);
        File.WriteAllText(Path.Combine(run, ClaudeRunFiles.CounterFileName), "41");

        ClaudeRunFileWriter.Write(TestData.Request(runDirectory: run, workingDirectory: Path.Combine(_dir, "wt")), TestData.Options());

        Assert.False(File.Exists(Path.Combine(run, ClaudeRunFiles.CounterFileName)));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("subscription", false)]
    [InlineData("api", true)]
    [InlineData("bedrock", true)]
    [InlineData("vertex", true)]
    public void The_environment_rule_is_on_for_runners_that_hold_a_key_or_credentials(string? runner, bool expected)
    {
        var policy = ClaudeRunFileWriter.BuildPolicy(TestData.Request() with { Runner = runner }, ClaudeRunFiles.For(_dir));

        Assert.Equal(expected, policy.DenyEnvironmentReads);
        Assert.Equal(expected, PolicyJson.Deserialize(PolicyJson.Serialize(policy)).DenyEnvironmentReads);
    }

    [Fact]
    public void Policy_json_round_trips_with_role_as_text()
    {
        var policy = ClaudeRunFileWriter.BuildPolicy(TestData.Request(), ClaudeRunFiles.For(_dir));
        string json = PolicyJson.Serialize(policy);

        Assert.Contains("\"Implementer\"", json);
        var back = PolicyJson.Deserialize(json);
        Assert.Equal(policy.Role, back.Role);
        Assert.Equal(policy.AllowedTools, back.AllowedTools);
        Assert.Equal(policy.CounterFile, back.CounterFile);
    }

    [Fact]
    public void Risk_paths_from_the_request_are_protected_too()
    {
        var request = TestData.Request() with { ProtectedPaths = new AutopilotConfig().RiskPaths };

        var policy = ClaudeRunFileWriter.BuildPolicy(request, ClaudeRunFiles.For(_dir));

        Assert.Contains(".autopilot/**", policy.ProtectedPaths);
        Assert.Contains("**/*.csproj", policy.ProtectedPaths);
        Assert.Contains("**/*.props", policy.ProtectedPaths);
        Assert.Contains("**/*.targets", policy.ProtectedPaths);
    }

    [Fact]
    public void Read_only_folders_reach_the_policy_and_survive_the_json()
    {
        var folder = Path.GetFullPath(Path.Combine(_dir, "ro"));
        var request = TestData.Request() with { ReadOnlyFolders = [folder] };

        var policy = ClaudeRunFileWriter.BuildPolicy(request, ClaudeRunFiles.For(_dir));

        Assert.Equal([folder], policy.ReadOnlyFolders);
        Assert.Equal([folder], PolicyJson.Deserialize(PolicyJson.Serialize(policy)).ReadOnlyFolders);
    }

    [Fact]
    public void The_secret_files_a_project_allows_reach_the_policy_and_survive_the_json()
    {
        var request = TestData.Request() with { SecretFilesReadable = ["src/Api/appsettings.Development.json"] };

        var policy = ClaudeRunFileWriter.BuildPolicy(request, ClaudeRunFiles.For(_dir));
        var back = PolicyJson.Deserialize(PolicyJson.Serialize(policy));

        Assert.Equal(["src/Api/appsettings.Development.json"], back.SecretFilesReadable);
        Assert.Null(ClaudeRunFileWriter.BuildPolicy(TestData.Request(), ClaudeRunFiles.For(_dir)).SecretFilesReadable);
    }

    [Fact]
    public void Configured_commands_reach_the_policy_and_survive_the_json()
    {
        const string build = "dotnet build \"App.sln\" -p:Deterministic=true";
        var request = TestData.Request() with { ConfiguredCommands = [build, "dotnet test \"App.sln\""] };

        var policy = ClaudeRunFileWriter.BuildPolicy(request, ClaudeRunFiles.For(_dir));
        var back = PolicyJson.Deserialize(PolicyJson.Serialize(policy));

        Assert.Equal([build, "dotnet test \"App.sln\""], back.ConfiguredCommands);
        Assert.Contains("configuredCommands", PolicyJson.Serialize(policy), StringComparison.Ordinal);
    }

    [Fact]
    public void A_policy_file_without_configured_commands_still_reads()
    {
        var policy = ClaudeRunFileWriter.BuildPolicy(TestData.Request(), ClaudeRunFiles.For(_dir));
        var node = System.Text.Json.Nodes.JsonNode.Parse(PolicyJson.Serialize(policy))!.AsObject();
        node.Remove("configuredCommands");

        var back = PolicyJson.Deserialize(node.ToJsonString());

        Assert.Null(policy.ConfiguredCommands);
        Assert.Null(back.ConfiguredCommands);
        Assert.Equal(policy.AllowedCommands, back.AllowedCommands);
    }

    [Fact]
    public void Default_hook_timeout_is_120_seconds()
    {
        Assert.Equal(120, TestData.Options().HookTimeoutSeconds);
    }
}
