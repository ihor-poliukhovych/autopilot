using Autopilot.ClaudeCode.Hooks;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.Tests;

public class FinalAnswerBackstopTests : IDisposable
{
    private const string Answer = """{"content":"done"}""";
    private const string Schema = """{"type":"object"}""";

    private readonly string _dir = TestData.NewTempDirectory();

    private string FinishedMarker => Path.Combine(_dir, "finished.txt");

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
    public async Task A_process_that_stays_alive_after_its_answer_is_a_succeeded_run()
    {
        var result = await RunFakeAsync(grace: TimeSpan.FromSeconds(1), limit: TimeSpan.FromMinutes(10));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("done", result.StructuredOutput!.Value.GetProperty("content").GetString());
        // The process was stopped after the grace period: it never got to the end of its script.
        Assert.False(File.Exists(FinishedMarker));
    }

    [Fact]
    public async Task A_time_limit_within_the_grace_period_still_takes_the_answer()
    {
        var result = await RunFakeAsync(grace: TimeSpan.FromMinutes(10), limit: TimeSpan.FromSeconds(10));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("done", result.StructuredOutput!.Value.GetProperty("content").GetString());
    }

    [Fact]
    public async Task The_hook_keeps_the_answer_until_the_next_tool_call()
    {
        string policy = Path.Combine(_dir, "policy.json");
        File.WriteAllText(policy, PolicyJson.Serialize(ClaudeRunFileWriter.BuildPolicy(
            TestData.Request(workingDirectory: _dir, runDirectory: _dir), ClaudeRunFiles.For(_dir))));

        async Task CallAsync(string tool, string input) => await PreToolUseHook.RunAsync(
            policy,
            new StringReader($$"""{"tool_name":"{{tool}}","tool_input":{{input}}}"""),
            new StringWriter(),
            new StringWriter());

        await CallAsync("StructuredOutput", Answer);
        Assert.Equal("done", FinalAnswerFile.TryRead(_dir, TimeSpan.Zero)!.Value.Answer.GetProperty("content").GetString());

        await CallAsync("BashOutput", "{}");
        Assert.Null(FinalAnswerFile.TryRead(_dir, TimeSpan.Zero));
    }

    /// <summary>A shell script in place of Claude Code: it writes the answer as the hook would and then does not exit.</summary>
    private async Task<Autopilot.Core.AgentRunResult> RunFakeAsync(TimeSpan grace, TimeSpan limit)
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        string run = Path.Combine(_dir, "run");
        string answerFile = FinalAnswerFile.PathIn(run);
        bool windows = OperatingSystem.IsWindows();
        string script = Path.Combine(_dir, windows ? "fake.cmd" : "fake.sh");
        File.WriteAllText(script, windows
            ? $"@echo {Answer}>\"{answerFile}\"\r\n@ping -n 120 127.0.0.1 >nul\r\n@echo done>\"{FinishedMarker}\"\r\n"
            : $"printf '%s' '{Answer}' > \"{answerFile}\"\nsleep 120\necho done > \"{FinishedMarker}\"\n");

        var options = TestData.Options() with
        {
            // Any file that exists passes the resolver; ConfigureProcess then starts the shell.
            ClaudeExecutable = Environment.ProcessPath!,
            Timeout = limit,
            AnswerGrace = grace,
            // Never the developer's real config folder.
            GetEnvironmentVariable = name => name == "CLAUDE_CONFIG_DIR" ? Path.Combine(_dir, "claude-config") : null,
            ConfigureProcess = info =>
            {
                info.FileName = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
                info.ArgumentList.Clear();
                if (windows)
                {
                    info.ArgumentList.Add("/c");
                }

                info.ArgumentList.Add(script);
            },
        };
        var request = TestData.Request(schema: Schema, workingDirectory: wt, runDirectory: run);

        return await new ClaudeCodeRunner(options).RunAsync(request, CancellationToken.None);
    }
}
