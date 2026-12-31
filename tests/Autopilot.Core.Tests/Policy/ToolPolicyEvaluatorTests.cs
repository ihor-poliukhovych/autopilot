using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Policy;

public class ToolPolicyEvaluatorTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "wt");

    private static ToolPolicy Policy(
        IReadOnlyList<string>? tools = null,
        IReadOnlyList<string>? writable = null,
        IReadOnlyList<string>? commands = null,
        int maxCalls = 10) => new(
        AgentRole.Implementer,
        Root,
        tools ?? ["Read", "Grep", "Glob", "Edit", "Write", "MultiEdit", "NotebookEdit", "Bash", "TodoWrite", "mcp__diag__search"],
        writable ?? ["src/**", "tests/**"],
        [".autopilot/**"],
        commands ?? ["dotnet build", "dotnet test", "git diff"],
        maxCalls,
        Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "counter"));

    private static ToolCall Call(string tool, object input) =>
        new(tool, JsonSerializer.SerializeToElement(input));

    private static PolicyDecision Eval(ToolCall call, ToolPolicy? policy = null, int callNumber = 1) =>
        ToolPolicyEvaluator.Evaluate(call, policy ?? Policy(), callNumber);

    [Theory]
    [InlineData("dotnet test --configuration Release", true)]
    [InlineData("dotnet build -c Release", false)]
    [InlineData("dotnet build --output bin2", false)]
    [InlineData("dotnet build --output=bin2", false)]
    [InlineData("dotnet build -obin2", false)]
    [InlineData("git diff --config", false)]
    [InlineData("git diff --config=x", false)]
    [InlineData("dotnet build -p:Foo=1", false)]
    public void Long_options_match_whole_names_only(string command, bool allowed)
    {
        Assert.Equal(allowed, Eval(Call("Bash", new { command })).Allowed);
    }

    [Theory]
    [InlineData("~")]
    [InlineData("~/.ssh")]
    [InlineData("~\\.ssh")]
    [InlineData("~someone/.ssh")]
    [InlineData(" ~/.ssh")]
    [InlineData("\uFEFF~/.ssh")]
    [InlineData(" /etc")]
    [InlineData("/etc\n")]
    [InlineData("src ")]
    public void A_path_the_tool_may_read_as_another_one_is_denied(string path)
    {
        foreach (var call in new[]
        {
            Call("Grep", new { pattern = "", path, output_mode = "content" }),
            Call("Glob", new { pattern = "*", path }),
            Call("Glob", new { pattern = path }),
            Call("Read", new { file_path = path }),
            Call("Write", new { file_path = path, content = "x" }),
        })
        {
            Assert.False(Eval(call, Policy(writable: ["**"])).Allowed, call.ToolName + " " + call.ToolInput);
        }
    }

    [Fact]
    public void A_tilde_inside_a_path_and_in_the_text_to_find_stays_allowed()
    {
        Assert.True(Eval(Call("Grep", new { pattern = "~/.ssh", path = "src" })).Allowed);
        Assert.True(Eval(Call("Read", new { file_path = "./~notes.txt" })).Allowed);
        Assert.True(Eval(Call("Read", new { file_path = "src/a~b.cs" })).Allowed);
        Assert.True(Eval(Call("Glob", new { pattern = "**/*~" })).Allowed);
    }

    [Fact]
    public void An_exclusion_never_widens_what_may_be_written()
    {
        // The policy is built from the project's writable paths only; a task's "!" entry is not an input of it.
        var policy = Policy(writable: ["src/Core/**", "!**/*Auth*.cs"]);

        Assert.True(Eval(Call("Write", new { file_path = Path.Combine(Root, "src", "Core", "Foo.cs"), content = "x" }), policy).Allowed);
        Assert.False(Eval(Call("Write", new { file_path = Path.Combine(Root, "src", "Core", "AuthHelper.cs"), content = "x" }), policy).Allowed);
        Assert.False(Eval(Call("Write", new { file_path = Path.Combine(Root, "docs", "Foo.md"), content = "x" }), policy).Allowed);
    }

    [Fact]
    public void The_own_session_tool_results_folder_is_readable_and_nothing_else_of_the_config_folder()
    {
        var config = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "cfg");
        var slug = Path.Combine(config, "projects", "slug");
        const string Session = "11111111-1111-1111-1111-111111111111";
        var transcript = Path.Combine(slug, Session + ".jsonl");
        var results = Path.Combine(slug, Session, "tool-results");
        ToolCall WithSession(string tool, object input, string? transcriptPath = null, string? sessionId = Session) =>
            new(tool, JsonSerializer.SerializeToElement(input), transcriptPath ?? transcript, sessionId);

        var file = Path.Combine(results, "abc.txt");
        Assert.True(Eval(WithSession("Read", new { file_path = file })).Allowed);
        Assert.True(Eval(WithSession("Grep", new { pattern = "x", path = file })).Allowed);
        Assert.True(Eval(WithSession("Grep", new { pattern = "x", path = results })).Allowed);
        Assert.True(Eval(WithSession("Glob", new { pattern = "*.txt", path = results })).Allowed);

        // No writes and no shell there.
        Assert.False(Eval(WithSession("Write", new { file_path = file, content = "x" })).Allowed);
        Assert.False(Eval(WithSession("Edit", new { file_path = file, old_string = "a", new_string = "b" })).Allowed);
        Assert.False(Eval(WithSession("NotebookEdit", new { notebook_path = file, new_source = "x" })).Allowed);
        Assert.False(Eval(WithSession("Bash", new { command = $"git diff {file}" })).Allowed);

        // Other sessions, other slugs, and the rest of the config folder stay denied.
        var denied = new[]
        {
            Path.Combine(slug, "22222222-2222-2222-2222-222222222222", "tool-results", "abc.txt"),
            Path.Combine(config, "projects", "other", Session, "tool-results", "abc.txt"),
            Path.Combine(config, ".credentials.json"),
            Path.Combine(config, "settings.json"),
            transcript,
            slug,
            Path.Combine(slug, Session),
            Path.Combine(results, "..", "..", "22222222-2222-2222-2222-222222222222", "tool-results", "abc.txt"),
            Path.Combine(results, "..", "..", "..", "..", ".credentials.json"),
        };
        foreach (var path in denied)
        {
            var decision = Eval(WithSession("Read", new { file_path = path }));
            Assert.False(decision.Allowed, path);
            Assert.Contains("outside the worktree", decision.Reason, StringComparison.Ordinal);
        }

        // No transcript path, a transcript of another shape or another session id: the old behaviour.
        Assert.False(Eval(Call("Read", new { file_path = file })).Allowed);
        Assert.False(Eval(WithSession("Read", new { file_path = file }, sessionId: "33333333-3333-3333-3333-333333333333")).Allowed);
        Assert.False(Eval(WithSession("Read", new { file_path = file }, transcriptPath: Path.Combine(config, "x", Session + ".jsonl"))).Allowed);
        Assert.False(Eval(WithSession("Read", new { file_path = file }, transcriptPath: "relative.jsonl")).Allowed);
    }

    [Fact]
    public void The_run_mcp_config_cannot_be_read_by_any_tool_or_named_in_a_shell_command()
    {
        var runFolder = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "runs", "1");
        var mcp = Path.Combine(runFolder, "mcp.json");
        var policy = Policy(commands: ["dotnet build", "cat"]) with
        {
            HiddenFiles = [mcp],
            ReadOnlyFolders = [Path.GetDirectoryName(runFolder)!],
        };

        Assert.True(Eval(Call("Read", new { file_path = Path.Combine(runFolder, "stdout.txt") }), policy).Allowed);
        foreach (var call in new[]
        {
            Call("Read", new { file_path = mcp }),
            Call("Read", new { file_path = mcp.Replace('\\', '/') }),
            Call("Grep", new { pattern = "x", path = mcp }),
            Call("Grep", new { pattern = "x", path = runFolder }),
            Call("Glob", new { pattern = "*.json", path = runFolder }),
            Call("Glob", new { pattern = mcp }),
            Call("Bash", new { command = $"cat {mcp}" }),
        })
        {
            var decision = Eval(call, policy);
            Assert.False(decision.Allowed, call.ToolInput.ToString());
            Assert.Contains("hidden-file", decision.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Shell_refusals_name_their_rule_and_nothing_is_loosened()
    {
        var policy = Policy(commands: ["dotnet build", "yt-dlp"]);
        string Reason(string command) => Eval(Call("Bash", new { command }), policy).Reason;

        Assert.Contains("(rule: allowed-commands", Reason("curl x"), StringComparison.Ordinal);
        Assert.Contains("'dotnet build', 'yt-dlp'", Reason("curl x"), StringComparison.Ordinal);
        Assert.Contains("(rule: forbidden-text)", Reason("dotnet build && curl x"), StringComparison.Ordinal);
        Assert.Contains("(rule: forbidden-argument)", Reason("dotnet build --output bin2"), StringComparison.Ordinal);
        Assert.Contains("(rule: environment-read)", Eval(Call("Bash", new { command = "env" }), policy with { DenyEnvironmentReads = true }).Reason, StringComparison.Ordinal);
        Assert.Contains("(rule: git-rm)", Reason("git rm -r src"), StringComparison.Ordinal);
        Assert.Contains("(rule: background)", Eval(Call("Bash", new { command = "dotnet build", run_in_background = true }), policy).Reason, StringComparison.Ordinal);
        Assert.True(Eval(Call("Bash", new { command = "yt-dlp --version" }), policy).Allowed);
        Assert.True(Eval(Call("Bash", new { command = "yt-dlp --skip-download --write-auto-subs --sub-langs ru --sub-format vtt --paths tmp-subs --no-update -- dQw4w9WgXcQ" }), policy).Allowed);
    }

    [Theory]
    [InlineData("yt-dlp --flat-playlist -J --playlist-end 15 https://www.youtube.com/@somechannel/videos", true, "")]
    [InlineData("yt-dlp HTTPS://WWW.YOUTUBE.COM/watch?v=abc", true, "")]
    [InlineData("yt-dlp https://www.youtube.com/@somechannel/videos", false, "")]
    [InlineData("yt-dlp https://other.example/x", false, "'other.example' is not in the allowedUrlHosts setting")]
    [InlineData("yt-dlp https://www.youtube.com.evil.example/x", false, "allowedUrlHosts")]
    [InlineData("yt-dlp https://evil.www.youtube.com/x", false, "allowedUrlHosts")]
    [InlineData("yt-dlp https://user@www.youtube.com/x", false, "plain http")]
    [InlineData("yt-dlp https://www.youtube.com\\@evil.example/x", false, "'\\'")]
    [InlineData("yt-dlp ftp://www.youtube.com/x", false, "contains ':'")]
    [InlineData("yt-dlp https://www.youtube.com/../x", false, "'..'")]
    [InlineData("yt-dlp --output=https://www.youtube.com/x", false, "not allowed")]
    [InlineData("yt-dlp C:\\Windows\\System32", false, "'\\'")]
    [InlineData("yt-dlp D:/other/file", false, "contains ':'")]
    public void A_url_argument_needs_its_host_in_the_allowed_url_hosts(string command, bool allowed, string reason)
    {
        var hosts = command.Contains("somechannel", StringComparison.Ordinal) && !allowed ? null : new[] { "www.youtube.com" };
        var decision = Eval(Call("Bash", new { command }), Policy(commands: ["yt-dlp"]) with { AllowedUrlHosts = hosts });

        Assert.Equal(allowed, decision.Allowed);
        Assert.Contains(reason, decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("autopilot task add --project x --label y area: what changes", true)]
    [InlineData("autopilot task add --project x --label y docs: fix the link", true)]
    [InlineData("autopilot task add --label y area: what changes", true)]
    [InlineData("autopilot task add --label y C:\\Windows\\System32", false)]
    [InlineData("autopilot task add --label y D:/other/file", false)]
    [InlineData("autopilot task add --label y a:b", false)]
    [InlineData("autopilot task add --label y --project other area: x", false)]
    [InlineData("autopilot task add --label y --workspace w area: x", false)]
    [InlineData("autopilot task add --label y --label z area: x", false)]
    [InlineData("autopilot task list area: x", false)]
    public void A_title_word_ending_in_a_colon_is_allowed_only_for_task_add(string command, bool allowed)
    {
        var policy = Policy(commands: ["autopilot task add --project x --label y", "autopilot task add --label y", "autopilot task list"]);

        Assert.Equal(allowed, Eval(Call("Bash", new { command }), policy).Allowed);
    }

    [Fact]
    public void Structured_output_is_allowed_without_being_listed_and_after_the_limit()
    {
        var policy = Policy(tools: ["Read"]);
        var call = Call("StructuredOutput", new { label = "agent-ready" });

        Assert.True(Eval(call, policy).Allowed);
        Assert.True(Eval(call, policy, callNumber: 10_000).Allowed);
    }

    [Fact]
    public void Skill_is_a_known_tool_that_a_role_gets_only_when_its_list_names_it()
    {
        Assert.Contains("Skill", ToolPolicyEvaluator.KnownTools);
        var call = Call("Skill", new { skill = "docs" });

        Assert.True(Eval(call, Policy(tools: ["Read", "Skill"])).Allowed);
        Assert.Contains("not allowed", Eval(call, Policy(tools: ["Read"])).Reason, StringComparison.Ordinal);
    }

    private static readonly string Extra = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "extra");

    private static ToolPolicy ScheduledPolicy() => Policy(tools: ["Read", "Write", "Edit", "Glob", "mcp__diag"], writable: ["**"]) with { ExtraFolders = [Extra] };

    [Fact]
    public void An_extra_folder_allows_a_write_inside_it()
    {
        Allowed(Eval(Call("Write", new { file_path = Path.Combine(Extra, "reports", "a.md"), content = "x" }), ScheduledPolicy()));
    }

    [Fact]
    public void The_mcp_file_of_a_repository_is_not_written_in_the_worktree_or_an_extra_folder()
    {
        var policy = ScheduledPolicy() with { ProtectedPaths = Autopilot.Core.Gate.MergeGate.ProtectedPaths };
        foreach (var path in new[]
        {
            ".mcp.json", "./.mcp.json", ".MCP.JSON", "src/../.mcp.json", Path.Combine(Root, ".mcp.json"),
            Path.Combine(Extra, ".mcp.json"), Path.Combine(Extra, "other-repo", ".Mcp.json"),
        })
        {
            Denied(Eval(Call("Write", new { file_path = path, content = "x" }), policy), "protected");
            Denied(Eval(Call("Edit", new { file_path = path, old_string = "a", new_string = "b" }), policy), "protected");
        }

        // Autopilot reads only the file in the root of the repository.
        Allowed(Eval(Call("Write", new { file_path = "samples/.mcp.json", content = "x" }), policy));
    }

    [Theory]
    [InlineData("other-folder/a.md")]
    [InlineData("../extra-sibling/a.md")]
    public void A_path_outside_the_worktree_and_the_extra_folders_is_denied(string relativeToExtra)
    {
        var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Extra)!, relativeToExtra));
        Assert.False(Eval(Call("Write", new { file_path = path, content = "x" }), ScheduledPolicy()).Allowed);
    }

    [Fact]
    public void A_dot_dot_escape_out_of_an_extra_folder_is_denied()
    {
        var escape = Extra + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "secret.txt";
        Assert.False(Eval(Call("Write", new { file_path = escape, content = "x" }), ScheduledPolicy()).Allowed);
        Assert.False(Eval(Call("Read", new { file_path = escape }), ScheduledPolicy()).Allowed);
    }

    [Fact]
    public void A_server_entry_allows_that_servers_tools_and_not_another_servers()
    {
        var policy = ScheduledPolicy();
        Allowed(Eval(Call("mcp__diag__search", new { query = "x" }), policy));
        Assert.False(Eval(Call("mcp__other__search", new { query = "x" }), policy).Allowed);
        Assert.False(Eval(Call("mcp__diagnostics__search", new { query = "x" }), policy).Allowed);
    }

    private static void Allowed(PolicyDecision decision)
    {
        Assert.True(decision.Allowed, decision.Reason);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
    }

    private static void Denied(PolicyDecision decision, string? reasonPart = null)
    {
        Assert.False(decision.Allowed, decision.Reason);
        Assert.False(string.IsNullOrWhiteSpace(decision.Reason));
        if (reasonPart is not null)
        {
            Assert.Contains(reasonPart, decision.Reason, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---------- call limit ----------

    [Fact]
    public void Call_at_the_limit_is_allowed()
    {
        Allowed(Eval(Call("Read", new { file_path = "src/a.cs" }), callNumber: 10));
    }

    [Fact]
    public void Call_after_the_limit_is_denied()
    {
        var decision = Eval(Call("Read", new { file_path = "src/a.cs" }), callNumber: 11);

        Denied(decision);
        Assert.Contains("hard ceiling of 10 tool calls", decision.Reason, StringComparison.Ordinal);
    }

    // ---------- allowed tools ----------

    [Fact]
    public void Tool_not_on_the_list_is_denied()
    {
        Denied(Eval(Call("WebFetch", new { url = "https://example.com", prompt = "x" })), "WebFetch");
    }

    [Theory]
    [InlineData("https://www.sec.gov/cgi-bin/browse", true)]
    [InlineData("https://sec.gov/x", true)]
    [InlineData("https://data.sec.gov/x", true)]
    [InlineData("https://notsec.gov/x", false)]
    [InlineData("https://example.com/", false)]
    [InlineData("http://www.sec.gov/x", false)]
    [InlineData("https://user:pw@www.sec.gov/x", false)]
    [InlineData("https://www.sec.gov:8443/x", false)]
    [InlineData("https://127.0.0.1/", false)]
    [InlineData("https://10.0.0.1/", false)]
    [InlineData("https://169.254.169.254/", false)]
    [InlineData("https://intranet.local/", false)]
    [InlineData("https://localhost/", false)]
    public void WebFetch_of_a_schedule_must_be_on_its_host_list_and_keeps_the_public_https_rules(string url, bool allowed)
    {
        // The private and local names are on the list on purpose: the list never opens them.
        var policy = Policy(tools: ["WebFetch", "WebSearch"]) with { WebFetchHosts = ["sec.gov", "127.0.0.1", "10.0.0.1", "169.254.169.254", "intranet.local", "localhost"] };

        Assert.Equal(allowed, Eval(Call("WebFetch", new { url, prompt = "x" }), policy).Allowed);
        Allowed(Eval(Call("WebSearch", new { query = "quarterly report" }), policy));
    }

    [Fact]
    public void WebFetch_without_a_host_list_keeps_the_research_rules_and_stays_denied_when_not_allowed()
    {
        var research = Policy(tools: ["WebFetch"]);

        Allowed(Eval(Call("WebFetch", new { url = "https://example.com/", prompt = "x" }), research));
        Denied(Eval(Call("WebFetch", new { url = "https://127.0.0.1/", prompt = "x" }), research));
        Denied(Eval(Call("WebFetch", new { url = "https://www.sec.gov/", prompt = "x" }), Policy() with { WebFetchHosts = ["sec.gov"] }), "WebFetch");
        // An empty host list allows nothing; only null means "no list".
        Denied(Eval(Call("WebFetch", new { url = "https://example.com/", prompt = "x" }), research with { WebFetchHosts = [] }));
    }

    [Fact]
    public void Tool_names_are_case_sensitive()
    {
        Denied(Eval(Call("read", new { file_path = "src/a.cs" })));
        Denied(Eval(Call("BASH", new { command = "dotnet build" })));
    }

    [Fact]
    public void Allowed_tool_without_paths_is_allowed()
    {
        Allowed(Eval(Call("mcp__diag__search", new { query = "error" })));
    }

    [Fact]
    public void Mcp_tool_not_on_list_is_denied()
    {
        Denied(Eval(Call("mcp__other__search", new { query = "error" })));
    }

    // ---------- paths inside the worktree ----------

    [Theory]
    [InlineData("src/a.cs")]
    [InlineData(@"src\a.cs")]
    [InlineData("./docs/readme.md")]
    [InlineData("src/../docs/readme.md")]
    public void Relative_paths_inside_the_worktree_are_allowed_for_reading(string path)
    {
        Allowed(Eval(Call("Read", new { file_path = path })));
    }

    [Fact]
    public void Absolute_path_inside_the_worktree_is_allowed()
    {
        Allowed(Eval(Call("Read", new { file_path = Path.Combine(Root, "src", "a.cs") })));
        Allowed(Eval(Call("Read", new { file_path = Path.Combine(Root, "src", "a.cs").Replace('\\', '/') })));
    }

    [Fact]
    public void Grep_and_Glob_on_the_worktree_root_are_allowed()
    {
        Allowed(Eval(Call("Grep", new { pattern = "TODO" })));
        Allowed(Eval(Call("Grep", new { pattern = "TODO", path = Root })));
        Allowed(Eval(Call("Glob", new { pattern = "**/*.cs", path = "src" })));
    }

    [Theory]
    [InlineData(@"..\..\x")]
    [InlineData("../../x")]
    [InlineData("../wt-other/secret.txt")]
    [InlineData("src/../../x")]
    [InlineData(@"\\server\share\file.txt")]
    [InlineData("//server/share/file.txt")]
    [InlineData(@"\\?\C:\Windows\win.ini")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData("src/a.cs:hidden")]
    public void Escaping_paths_are_denied(string path)
    {
        Denied(Eval(Call("Read", new { file_path = path })));
    }

    [Fact]
    public void Absolute_path_outside_the_worktree_is_denied()
    {
        var outside = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "other", "a.cs");

        Denied(Eval(Call("Read", new { file_path = outside })), "outside");
    }

    [Fact]
    public void Sibling_folder_with_same_prefix_is_denied()
    {
        Denied(Eval(Call("Read", new { file_path = Root + "-evil" + Path.DirectorySeparatorChar + "a.cs" })), "outside");
    }

    [Fact]
    public void Other_drive_is_denied()
    {
        if (!OperatingSystem.IsWindows())
        {
            Denied(Eval(Call("Read", new { file_path = @"C:\other\a.cs" })));
            return;
        }

        var rootDrive = char.ToUpperInvariant(Path.GetFullPath(Root)[0]);
        var otherDrive = rootDrive == 'C' ? 'D' : 'C';

        Denied(Eval(Call("Read", new { file_path = $@"{otherDrive}:\other\a.cs" })), "outside");
        Denied(Eval(Call("Read", new { file_path = @"C:\other" })));
        Denied(Eval(Call("Read", new { file_path = "C:other.txt" })));
    }

    [Fact]
    public void Root_relative_path_is_denied_unless_it_lands_inside()
    {
        // "/etc/passwd" (or "\Windows\win.ini") resolves against the drive or file system root.
        Denied(Eval(Call("Read", new { file_path = "/etc/passwd" })));
        Denied(Eval(Call("Read", new { file_path = @"\Windows\win.ini" })));
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".git")]
    [InlineData(@".GIT\hooks\pre-commit")]
    [InlineData("src/../.git/HEAD")]
    public void Git_folder_is_denied(string path)
    {
        Denied(Eval(Call("Read", new { file_path = path })), ".git");
        Denied(Eval(Call("Grep", new { pattern = "x", path })), ".git");
    }

    [Fact]
    public void Git_folder_by_absolute_path_is_denied()
    {
        Denied(Eval(Call("Read", new { file_path = Path.Combine(Root, ".git", "config") })), ".git");
    }

    [Fact]
    public void Files_named_like_git_are_not_the_git_folder()
    {
        Allowed(Eval(Call("Read", new { file_path = ".gitignore" })));
        Allowed(Eval(Call("Read", new { file_path = "src/.git-notes.md" })));
    }

    [Fact]
    public void Path_fields_are_checked_for_every_tool()
    {
        Denied(Eval(Call("mcp__diag__search", new { query = "x", path = "../../x" })));
        Denied(Eval(Call("Glob", new { pattern = "*.cs", path = "../.." })));
    }

    [Fact]
    public void Path_field_that_is_not_a_string_is_denied()
    {
        Denied(Eval(Call("Read", new { file_path = 5 })));
        Denied(Eval(Call("Read", new { file_path = "" })));
    }

    [Theory]
    [InlineData("../**/*.cs")]
    [InlineData("/etc/*")]
    [InlineData(@"C:\**\*.cs")]
    public void Glob_pattern_reaching_outside_is_denied(string pattern)
    {
        Denied(Eval(Call("Glob", new { pattern })));
    }

    // ---------- write tools ----------

    [Fact]
    public void Write_inside_writable_paths_is_allowed()
    {
        Allowed(Eval(Call("Write", new { file_path = "src/a.cs", content = "x" })));
        Allowed(Eval(Call("Edit", new { file_path = Path.Combine(Root, "tests", "aTests.cs"), old_string = "a", new_string = "b" })));
        Allowed(Eval(Call("MultiEdit", new { file_path = @"src\b.cs", edits = Array.Empty<object>() })));
        Allowed(Eval(Call("NotebookEdit", new { notebook_path = "src/n.ipynb", new_source = "x" })));
    }

    [Theory]
    [InlineData("Write")]
    [InlineData("Edit")]
    [InlineData("MultiEdit")]
    public void Write_outside_writable_paths_is_denied(string tool)
    {
        Denied(Eval(Call(tool, new { file_path = "docs/readme.md", content = "x" })), "writable");
        Denied(Eval(Call(tool, new { file_path = "README.md", content = "x" })), "writable");
    }

    [Fact]
    public void NotebookEdit_outside_writable_paths_is_denied()
    {
        Denied(Eval(Call("NotebookEdit", new { notebook_path = "notebooks/n.ipynb", new_source = "x" })), "writable");
    }

    [Fact]
    public void Write_tool_without_a_path_is_denied()
    {
        Denied(Eval(Call("Write", new { content = "x" })));
        Denied(Eval(Call("NotebookEdit", new { file_path = "src/n.ipynb", new_source = "x" })));
    }

    [Fact]
    public void Write_to_protected_path_is_denied_even_when_writable()
    {
        var policy = Policy(writable: ["**"]);

        Denied(Eval(Call("Write", new { file_path = ".autopilot/autopilot.json", content = "{}" }), policy), "protected");
        Denied(Eval(Call("Edit", new { file_path = @".\.AUTOPILOT\tasks\1.md", old_string = "a", new_string = "b" }), policy), "protected");
        Denied(Eval(Call("Edit", new { file_path = "src/../.autopilot/autopilot.json", old_string = "a", new_string = "b" }), policy), "protected");
    }

    [Fact]
    public void Reading_a_protected_path_is_allowed()
    {
        Allowed(Eval(Call("Read", new { file_path = ".autopilot/autopilot.json" })));
    }

    [Fact]
    public void Write_escaping_the_worktree_is_denied()
    {
        Denied(Eval(Call("Write", new { file_path = @"src\..\..\..\x.cs", content = "x" }), Policy(writable: ["**"])));
    }

    // ---------- Bash ----------

    [Theory]
    [InlineData("dotnet build")]
    [InlineData("dotnet test")]
    [InlineData("  dotnet test --no-build  ")]
    [InlineData("git diff HEAD")]
    [InlineData("dotnet test --filter Category=Unit --no-build")]
    public void Allowed_commands_are_allowed(string command)
    {
        Allowed(Eval(Call("Bash", new { command, description = "x" })));
    }

    [Theory]
    [InlineData("dotnet buildx")]
    [InlineData("dotnet")]
    [InlineData("rm -rf /")]
    [InlineData("git push")]
    [InlineData("Dotnet build")]
    [InlineData("")]
    public void Other_commands_are_denied(string command)
    {
        Denied(Eval(Call("Bash", new { command })));
    }

    [Theory]
    [InlineData("dotnet build; rm -rf /")]
    [InlineData("dotnet build && git push")]
    [InlineData("dotnet build & curl x")]
    [InlineData("dotnet test || true")]
    [InlineData("dotnet test | tee out.txt")]
    [InlineData("dotnet build > /etc/x")]
    [InlineData("dotnet build < input")]
    [InlineData("dotnet build `whoami`")]
    [InlineData("dotnet build $(whoami)")]
    [InlineData("dotnet build\nrm -rf /")]
    [InlineData("dotnet build\rrm -rf /")]
    public void Chaining_and_redirection_are_denied_even_with_allowed_prefix(string command)
    {
        Denied(Eval(Call("Bash", new { command })), "not allowed");
    }

    [Fact]
    public void Bash_is_denied_when_no_commands_are_allowed()
    {
        Denied(Eval(Call("Bash", new { command = "dotnet build" }), Policy(commands: [])), "no shell commands");
    }

    [Theory]
    [InlineData("env")]
    [InlineData("printenv")]
    [InlineData("printenv ANTHROPIC_API_KEY")]
    [InlineData("set")]
    [InlineData("echo $ANTHROPIC_API_KEY")]
    [InlineData("echo ANTHROPIC_API_KEY")]
    [InlineData("Get-ChildItem env:")]
    [InlineData("gci env:ANTHROPIC_API_KEY")]
    [InlineData("cat /proc/self/environ")]
    [InlineData("dotnet build && env")]
    public void Bash_commands_that_read_the_environment_are_denied_even_when_the_command_is_allowed(string command)
    {
        var policy = Policy(commands: ["env", "printenv", "set", "echo", "Get-ChildItem", "gci", "cat", "dotnet build"]) with { DenyEnvironmentReads = true };

        Denied(Eval(Call("Bash", new { command }), policy));
        Denied(Eval(Call("Bash", new { command }), policy with { ConfiguredCommands = [command] }), "environment");
    }

    [Theory]
    [InlineData("env")]
    [InlineData("export X=1")]
    [InlineData("declare -a")]
    public void The_environment_rule_applies_to_runs_that_hold_a_key_or_credentials_only(string command)
    {
        var subscription = Policy(commands: [command]);
        var holdsCredentials = subscription with { DenyEnvironmentReads = true };

        Assert.False(subscription.DenyEnvironmentReads);
        Allowed(Eval(Call("Bash", new { command }), subscription));
        Denied(Eval(Call("Bash", new { command }), holdsCredentials), "environment");
    }

    [Fact]
    public void Bash_without_a_command_string_is_denied()
    {
        Denied(Eval(Call("Bash", new { description = "x" })));
        Denied(Eval(Call("Bash", new { command = 1 })));
    }

    // ---------- fail closed ----------

    [Fact]
    public void Relative_worktree_root_is_denied()
    {
        var policy = Policy() with { WorktreeRoot = "relative/wt" };

        Denied(Eval(Call("Read", new { file_path = "src/a.cs" }), policy));
    }

    [Fact]
    public void Input_that_is_not_an_object_still_needs_a_path_for_writes()
    {
        Denied(Eval(new ToolCall("Write", JsonSerializer.SerializeToElement("src/a.cs"))));
    }

    // ---------- tools without a policy ----------

    [Theory]
    [InlineData("PowerShell")]
    [InlineData("Task")]
    [InlineData("Agent")]
    [InlineData("TodoWrite")]
    [InlineData("mcp__")]
    public void Tools_without_an_evaluator_are_denied_even_when_listed(string tool)
    {
        var policy = Policy(tools: ["Read", tool]);

        var decision = Eval(Call(tool, new { command = "dir" }), policy);

        Denied(decision);
        Assert.Equal($"no policy for tool {tool}", decision.Reason);
    }

    [Fact]
    public void Known_tools_still_need_to_be_listed()
    {
        Denied(Eval(Call("Grep", new { pattern = "x" }), Policy(tools: ["Read"])), "not allowed");
    }

    // ---------- Bash arguments ----------

    [Theory]
    [InlineData("git diff --output=x.txt")]
    [InlineData("git diff -ox.txt")]
    [InlineData("git diff --no-index a b")]
    [InlineData("git diff --ext-diff")]
    [InlineData("dotnet test --exec x")]
    [InlineData("git diff --config x")]
    [InlineData("git diff -c core.pager=x")]
    [InlineData("git diff --git-dir=x")]
    [InlineData("git diff --work-tree=x")]
    [InlineData("git diff -C x")]
    [InlineData("dotnet build --source x")]
    [InlineData("dotnet build --property Foo=1")]
    [InlineData("dotnet build -p:Foo=1")]
    [InlineData("dotnet build /p:Foo=1")]
    [InlineData("dotnet build /P:Foo=1")]
    [InlineData("dotnet build x/../y")]
    [InlineData("dotnet build C:x")]
    [InlineData("dotnet build /etc/passwd")]
    public void Risky_arguments_after_an_allowed_prefix_are_denied(string command)
    {
        Denied(Eval(Call("Bash", new { command })), "argument");
    }

    [Theory]
    [InlineData("dotnet build $HOME")]
    [InlineData("dotnet build ~")]
    [InlineData("dotnet build %USERPROFILE%")]
    [InlineData("dotnet build \"a b\"")]
    [InlineData("dotnet build 'a b'")]
    public void Variables_home_and_quotes_are_denied(string command)
    {
        Denied(Eval(Call("Bash", new { command })), "not allowed");
    }

    [Fact]
    public void Argument_rules_are_named_in_one_list()
    {
        Assert.Contains("--no-index", ToolPolicyEvaluator.ForbiddenArgumentPrefixes);
        Assert.Contains("/p:", ToolPolicyEvaluator.ForbiddenArgumentPrefixes);
    }

    // ---------- links ----------

    [Fact]
    public void Path_through_a_junction_or_symlink_is_denied()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(root, "outside");
        var worktree = Path.Combine(root, "wt");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Combine(worktree, "src"));
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "x");
        try
        {
            if (!LinkHelper.TryCreateDirectoryLink(Path.Combine(worktree, "src", "linked"), outside))
            {
                return; // The machine cannot create links; nothing to check.
            }

            var policy = Policy(writable: ["**"]) with { WorktreeRoot = worktree };

            Denied(Eval(Call("Read", new { file_path = "src/linked/secret.txt" }), policy), "link");
            Denied(Eval(Call("Write", new { file_path = "src/linked/new.cs", content = "x" }), policy), "link");
            Denied(Eval(Call("Grep", new { pattern = "x", path = "src/linked" }), policy), "link");
            Allowed(Eval(Call("Read", new { file_path = "src/other.cs" }), policy));
            Allowed(Eval(Call("Write", new { file_path = "src/new/deeper/file.cs", content = "x" }), policy));
        }
        finally
        {
            LinkHelper.DeleteTree(root);
        }
    }

    [Theory]
    [InlineData("git rm src/Old.cs")]
    [InlineData("git rm -q src/Old.cs tests/OldTests.cs")]
    [InlineData("git rm --quiet -- src/Old.cs")]
    public void The_implementer_may_git_rm_files_inside_its_writable_paths(string command)
    {
        // The implementer can write or empty these files with Write, so removing them is the same right (a reviewer asked to
        // delete a leftover file and the run looped because no tool could do it).
        var decision = Eval(Call("Bash", new { command }));

        Assert.True(decision.Allowed, decision.Reason);
    }

    [Theory]
    [InlineData("git rm docs/Old.md", "outside the writable paths")]
    [InlineData("git rm .autopilot/autopilot.json", "protected")]
    [InlineData("git rm -r src", "-r")]
    [InlineData("git rm --cached src/Old.cs", "--cached")]
    [InlineData("git rm -f src/Old.cs", "-f")]
    [InlineData("git rm src/*.cs", "pattern")]
    [InlineData("git rm src", "needs files")]
    [InlineData("git rm ../outside/Old.cs", "..")]
    [InlineData("git rm src/sub/../Old.cs", "..")]
    [InlineData("git rm", "needs files")]
    [InlineData("git rm src/Old.cs; git push", "")]
    public void A_git_rm_outside_the_writable_files_or_with_other_options_is_denied(string command, string because)
    {
        Directory.CreateDirectory(Path.Combine(Root, "src"));
        var decision = Eval(Call("Bash", new { command }));

        Assert.False(decision.Allowed);
        Assert.Contains(because, decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_role_that_cannot_write_may_not_git_rm()
    {
        var reviewer = Policy(tools: ["Read", "Grep", "Glob", "Bash"], writable: []);

        Assert.False(Eval(Call("Bash", new { command = "git rm src/Old.cs" }), reviewer).Allowed);
    }
}

internal static class LinkHelper
{
    /// <summary>Creates a junction on Windows (no admin rights needed) or a symlink elsewhere.</summary>
    public static bool TryCreateDirectoryLink(string link, string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target })
                {
                    start.ArgumentList.Add(argument);
                }

                using var process = System.Diagnostics.Process.Start(start)!;
                process.WaitForExit(30_000);
                return process.ExitCode == 0 && Directory.Exists(link);
            }

            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public static void DeleteTree(string root)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToList())
            {
                if (new DirectoryInfo(dir).LinkTarget is not null)
                {
                    Directory.Delete(dir); // Removes the link only, never the target's files.
                }
            }

            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
