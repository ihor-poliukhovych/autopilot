using System.Text.Json;
using Autopilot.ClaudeCode.Hooks;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.Tests;

public class PreToolUseHookTests : IDisposable
{
    // Shape taken from a real PreToolUse call of Claude Code 2.1.332 (ids and paths anonymised).
    private const string ReadCall = """
        {"session_id":"00000000-0000-0000-0000-000000000000","transcript_path":"C:\\work\\t.jsonl","cwd":"C:\\work\\repo","permission_mode":"dontAsk","hook_event_name":"PreToolUse","tool_name":"Read","tool_input":{"file_path":"C:\\work\\repo\\hello.txt"},"tool_use_id":"toolu_00000000000000000000"}
        """;

    private readonly string _dir = TestData.NewTempDirectory();
    private readonly string _policyFile;
    private readonly ToolPolicy _policy;

    public PreToolUseHookTests()
    {
        _policyFile = Path.Combine(_dir, "policy.json");
        _policy = new ToolPolicy(
            AgentRole.Implementer,
            Path.Combine(_dir, "wt"),
            ["Read"],
            ["src/**"],
            [".autopilot/**"],
            [],
            5,
            Path.Combine(_dir, "count"));
        File.WriteAllText(_policyFile, PolicyJson.Serialize(_policy));
    }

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

    private sealed record Outcome(int ExitCode, string Stdout, string Stderr);

    private async Task<Outcome> Run(string input, Func<ToolCall, ToolPolicy, int, PolicyDecision> evaluate, Func<string, int>? counter = null, string? policyFile = null)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int code = await PreToolUseHook.RunAsync(policyFile ?? _policyFile, new StringReader(input), stdout, stderr, evaluate, counter ?? (_ => 1));
        return new Outcome(code, stdout.ToString(), stderr.ToString());
    }

    private string[] LogLines() => File.ReadAllLines(Path.Combine(_dir, PreToolUseHook.LogFileName));

    [Fact]
    public void The_hook_input_carries_the_transcript_path_and_session_id_and_both_may_be_missing()
    {
        var call = PreToolUseHook.ParseCall(ReadCall);
        Assert.Equal(@"C:\work\t.jsonl", call.TranscriptPath);
        Assert.Equal("00000000-0000-0000-0000-000000000000", call.SessionId);

        var bare = PreToolUseHook.ParseCall("""{"tool_name":"Read","tool_input":{}}""");
        Assert.Null(bare.TranscriptPath);
        Assert.Null(bare.SessionId);
    }

    [Fact]
    public async Task The_fourth_call_of_a_capped_command_is_denied_with_exit_two_and_the_first_three_pass()
    {
        const string prefix = "autopilot task add --project demo --label process-improvement";
        var policy = _policy with { AllowedTools = ["Bash"], AllowedCommands = [prefix], CommandLimits = new Dictionary<string, int> { [prefix] = 3 } };
        File.WriteAllText(_policyFile, PolicyJson.Serialize(policy));
        var call = JsonSerializer.Serialize(new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command = prefix + " Fix it" } });

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(0, (await Run(call, (_, _, _) => PolicyDecision.Allow())).ExitCode);
        }

        var fourth = await Run(call, (_, _, _) => PolicyDecision.Allow());
        Assert.Equal(2, fourth.ExitCode);
        Assert.Contains("at most 3", fourth.Stderr);
    }

    [Theory]
    [InlineData("yt-dlp --version", true)]
    [InlineData("yt-dlp --skip-download --write-auto-subs --sub-langs ru --sub-format vtt --paths tmp-subs --no-update -- dQw4w9WgXcQ", true)]
    [InlineData("yt-dlpx --version", false)]
    [InlineData("curl https://example.com", false)]
    public async Task A_hyphenated_allowed_entry_allows_its_commands_and_a_refusal_names_rule_entries_and_policy_file(string command, bool allowed)
    {
        File.WriteAllText(_policyFile, PolicyJson.Serialize(_policy with { AllowedTools = ["Bash"], AllowedCommands = ["dotnet build", "yt-dlp"] }));
        var call = JsonSerializer.Serialize(new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command } });
        var stderr = new StringWriter();

        var code = await PreToolUseHook.RunAsync(_policyFile, new StringReader(call), new StringWriter(), stderr);

        Assert.Equal(allowed ? 0 : 2, code);
        if (!allowed)
        {
            var reason = stderr.ToString();
            Assert.StartsWith($"shell command '{command}' is not on the allowed list", reason, StringComparison.Ordinal);
            Assert.Contains("rule: allowed-commands", reason, StringComparison.Ordinal);
            Assert.Contains("'dotnet build', 'yt-dlp'", reason, StringComparison.Ordinal);
            Assert.Contains(Path.GetFullPath(_policyFile), reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Allow_writes_nothing_and_returns_zero()
    {
        var outcome = await Run(ReadCall, (_, _, _) => PolicyDecision.Allow());

        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal(string.Empty, outcome.Stdout);
        Assert.Equal(string.Empty, outcome.Stderr);
    }

    [Fact]
    public async Task Evaluator_gets_the_call_the_policy_and_the_count()
    {
        ToolCall? seenCall = null;
        ToolPolicy? seenPolicy = null;
        int seenNumber = 0;
        string? counterFile = null;

        await Run(
            ReadCall,
            (c, p, n) => { seenCall = c; seenPolicy = p; seenNumber = n; return PolicyDecision.Allow(); },
            f => { counterFile = f; return 7; });

        Assert.Equal("Read", seenCall!.ToolName);
        Assert.Equal("C:\\work\\repo\\hello.txt", seenCall.ToolInput.GetProperty("file_path").GetString());
        Assert.Equal(_policy.CounterFile, counterFile);
        Assert.Equal(7, seenNumber);
        Assert.Equal(_policy.WorktreeRoot, seenPolicy!.WorktreeRoot);
        Assert.Equal(_policy.AllowedTools, seenPolicy.AllowedTools);
        Assert.Equal(AgentRole.Implementer, seenPolicy.Role);
    }

    [Fact]
    public async Task Deny_writes_the_documented_json_and_returns_two()
    {
        var outcome = await Run(ReadCall, (_, _, _) => PolicyDecision.Deny("outside writable paths"));

        Assert.Equal(PreToolUseHook.DenyExitCode, outcome.ExitCode);
        Assert.Equal(2, outcome.ExitCode);
        using var doc = JsonDocument.Parse(outcome.Stdout);
        var output = doc.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal("PreToolUse", output.GetProperty("hookEventName").GetString());
        Assert.Equal("deny", output.GetProperty("permissionDecision").GetString());
        Assert.Equal("outside writable paths", output.GetProperty("permissionDecisionReason").GetString());
        Assert.Contains("outside writable paths", outcome.Stderr);
    }

    [Fact]
    public async Task Evaluator_exception_denies()
    {
        var outcome = await Run(ReadCall, (_, _, _) => throw new InvalidOperationException("bug"));

        Assert.Equal(2, outcome.ExitCode);
        Assert.Contains("\"deny\"", outcome.Stdout);
        Assert.Contains("bug", outcome.Stderr);
    }

    [Fact]
    public async Task Counter_exception_denies()
    {
        var outcome = await Run(ReadCall, (_, _, _) => PolicyDecision.Allow(), _ => throw new IOException("locked"));

        Assert.Equal(2, outcome.ExitCode);
        Assert.Contains("locked", outcome.Stderr);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"tool_input\":{}}")]
    [InlineData("{\"hook_event_name\":\"PostToolUse\",\"tool_name\":\"Read\"}")]
    public async Task Unreadable_input_denies(string input)
    {
        bool evaluated = false;
        var outcome = await Run(input, (_, _, _) => { evaluated = true; return PolicyDecision.Allow(); });

        Assert.Equal(2, outcome.ExitCode);
        Assert.False(evaluated);
        Assert.NotEqual(string.Empty, outcome.Stderr);
    }

    [Fact]
    public async Task Missing_policy_file_denies()
    {
        var outcome = await Run(ReadCall, (_, _, _) => PolicyDecision.Allow(), policyFile: Path.Combine(_dir, "missing.json"));

        Assert.Equal(2, outcome.ExitCode);
        Assert.Contains("FileNotFoundException", outcome.Stderr);
    }

    [Fact]
    public async Task Broken_policy_file_denies()
    {
        File.WriteAllText(_policyFile, "{ broken");
        var outcome = await Run(ReadCall, (_, _, _) => PolicyDecision.Allow());

        Assert.Equal(2, outcome.ExitCode);
    }

    [Fact]
    public async Task Each_decision_is_logged_without_tool_input()
    {
        await Run(ReadCall, (_, _, _) => PolicyDecision.Allow("fine"), _ => 1);
        await Run(ReadCall, (_, _, _) => PolicyDecision.Deny("limit reached"), _ => 2);

        string[] lines = LogLines();
        Assert.Equal(2, lines.Length);

        using var first = JsonDocument.Parse(lines[0]);
        Assert.Equal("Read", first.RootElement.GetProperty("tool").GetString());
        Assert.Equal("allow", first.RootElement.GetProperty("decision").GetString());
        Assert.Equal("fine", first.RootElement.GetProperty("reason").GetString());
        Assert.Equal(1, first.RootElement.GetProperty("call").GetInt32());
        Assert.True(first.RootElement.TryGetProperty("time", out _));

        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal("deny", second.RootElement.GetProperty("decision").GetString());

        Assert.All(lines, l => Assert.DoesNotContain("hello.txt", l));
    }

    private static string BashCall(string command) =>
        JsonSerializer.Serialize(new { hook_event_name = "PreToolUse", tool_name = "Bash", tool_input = new { command } });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_Bash_line_has_the_command_for_an_allowed_and_a_denied_call(bool allowed)
    {
        const string command = "dotnet test --filter FullyQualifiedName~ReleaseRunTests";

        await Run(BashCall(command), (_, _, _) => allowed ? PolicyDecision.Allow("why") : PolicyDecision.Deny("why"), _ => 3);

        using var line = JsonDocument.Parse(Assert.Single(LogLines()));
        Assert.Equal(command, line.RootElement.GetProperty("command").GetString());
        Assert.Equal("Bash", line.RootElement.GetProperty("tool").GetString());
        Assert.Equal(3, line.RootElement.GetProperty("call").GetInt32());
        Assert.Equal(allowed ? "allow" : "deny", line.RootElement.GetProperty("decision").GetString());
        Assert.Equal("why", line.RootElement.GetProperty("reason").GetString());
        Assert.True(line.RootElement.TryGetProperty("time", out _));
    }

    [Fact]
    public async Task A_long_Bash_command_is_cut_to_200_characters_on_one_line()
    {
        string command = "echo \"a\"\n" + new string('x', 500);

        await Run(BashCall(command), (_, _, _) => PolicyDecision.Allow());

        using var line = JsonDocument.Parse(Assert.Single(LogLines()));
        Assert.Equal(command[..200], line.RootElement.GetProperty("command").GetString());
    }

    [Fact]
    public async Task The_cut_does_not_split_a_surrogate_pair()
    {
        string command = new string('x', 199) + "\U0001F600tail";

        await Run(BashCall(command), (_, _, _) => PolicyDecision.Allow());

        using var line = JsonDocument.Parse(Assert.Single(LogLines()));
        Assert.Equal(new string('x', 199), line.RootElement.GetProperty("command").GetString());
    }

    [Fact]
    public async Task A_line_for_another_tool_has_no_command_even_when_its_input_has_one()
    {
        var call = JsonSerializer.Serialize(new { hook_event_name = "PreToolUse", tool_name = "Monitor", tool_input = new { command = "secret-text" } });

        await Run(call, (_, _, _) => PolicyDecision.Allow());

        string line = Assert.Single(LogLines());
        Assert.DoesNotContain("secret-text", line);
        using var document = JsonDocument.Parse(line);
        Assert.False(document.RootElement.TryGetProperty("command", out _));
    }

    [Fact]
    public void Deny_json_matches_the_documented_shape()
    {
        Assert.Equal(
            "{\"hookSpecificOutput\":{\"hookEventName\":\"PreToolUse\",\"permissionDecision\":\"deny\",\"permissionDecisionReason\":\"r\"}}",
            PreToolUseHook.BuildDenyJson("r"));
    }

    [Fact]
    public async Task Log_lines_keep_quotes_and_plus_readable()
    {
        await Run(ReadCall, (_, _, _) => PolicyDecision.Deny("shell command 'a+b' contains '\"'"), _ => 1);

        string line = Assert.Single(LogLines());
        Assert.Contains("a+b", line);
        Assert.DoesNotContain(@"\u0022", line);
        Assert.DoesNotContain(@"\u002B", line);
        Assert.DoesNotContain(@"\u0027", line);
    }
}

public class TextCaptureTests
{
    /// <summary>A reader that returns some text once and then never ends, like a pipe a grandchild holds open.</summary>
    private sealed class HangingReader(string first) : TextReader
    {
        private bool _sent;

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent)
            {
                return new ValueTask<int>(new TaskCompletionSource<int>().Task);
            }

            _sent = true;
            first.AsSpan().CopyTo(buffer.Span);
            return new ValueTask<int>(first.Length);
        }
    }

    [Fact]
    public async Task Returns_what_was_read_when_the_stream_never_ends()
    {
        var capture = Autopilot.Core.Process.TextCapture.Start(new HangingReader("partial output"));

        // The call must return although the stream never ends: one that waited for the end would hang here.
        string text = await Autopilot.TestSupport.Wait.ForAsync(capture.TextAfterAsync(TimeSpan.FromMilliseconds(200)), "the text read so far");

        Assert.Equal("partial output", text);
        Assert.False(capture.Completion.IsCompleted);
    }

    [Fact]
    public async Task Reads_to_the_end_of_a_finished_stream()
    {
        var capture = Autopilot.Core.Process.TextCapture.Start(new StringReader(new string('x', 10_000)));

        Assert.Equal(10_000, (await capture.TextAfterAsync(TimeSpan.FromSeconds(10))).Length);
    }
}
