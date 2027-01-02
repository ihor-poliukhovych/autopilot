using Autopilot.Core;
using Autopilot.Core.Evals;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>The runner gives each run the config folder of the next sign-in in turn (ADR 0074).</summary>
public sealed class SignInTurnTests : IDisposable
{
    private readonly string _dir = TestData.NewTempDirectory();

    private string Seen => Path.Combine(_dir, "seen.txt");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ClaudeCodeRunner Runner(params string[] signIns) => FailingWith(null, UsageLimitJson, signIns);

    /// <summary>A fake claude; with <paramref name="failingFolder"/> the run in that config folder prints a usage limit (or a lost login), the others succeed.</summary>
    private ClaudeCodeRunner Failing(string failingFolder, params string[] signIns) => FailingWith(failingFolder, UsageLimitJson, signIns);

    private const string UsageLimitJson = """{"type":"result","subtype":"success","is_error":true,"result":"You've hit your 5-hour limit · resets 7pm (UTC)"}""";
    private const string LostLoginJson = """{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login"}""";
    private const string GoodJson = """{"type":"result","subtype":"success","is_error":false,"result":"OK","num_turns":1}""";

    private ClaudeCodeRunner FailingWith(string? failingFolder, string failingJson, params string[] signIns)
    {
        var ws = new Autopilot.Core.Workspace.Workspace(Path.Combine(_dir, "ws"));
        var list = new ClaudeSignIns(new WorkspaceSettings(ws));
        foreach (var name in signIns)
        {
            list.Add(name, Path.Combine(_dir, name));
        }

        bool windows = OperatingSystem.IsWindows();
        string script = Path.Combine(_dir, windows ? "fake.cmd" : "fake.sh");
        string bad = Path.Combine(_dir, "bad.json");
        string good = Path.Combine(_dir, "good.json");
        File.WriteAllText(bad, failingJson);
        File.WriteAllText(good, GoodJson);
        string failing = failingFolder is null ? "?" : Path.Combine(_dir, failingFolder);
        File.WriteAllText(script, windows
            ? $"@echo [%CLAUDE_CONFIG_DIR%]>>\"{Seen}\"\r\n@if \"%CLAUDE_CONFIG_DIR%\"==\"{failing}\" (type \"{bad}\") else (type \"{good}\")\r\n"
            : $"echo \"[$CLAUDE_CONFIG_DIR]\" >> \"{Seen}\"\nif [ \"$CLAUDE_CONFIG_DIR\" = \"{failing}\" ]; then cat \"{bad}\"; else cat \"{good}\"; fi\n");
        return new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            SignIns = new ClaudeSignInRotation(ws),
            GetEnvironmentVariable = name => name == "CLAUDE_CONFIG_DIR" ? Path.Combine(_dir, "default-config") : null,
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
        });
    }

    private Task<AgentRunResult> RunAsync(ClaudeCodeRunner runner, string? signIn = null)
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var request = TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")) with { SignIn = signIn };
        return runner.RunAsync(request, CancellationToken.None);
    }

    private string[] Folders() => File.ReadAllLines(Seen).Select(l => l.Trim().Trim('[', ']')).ToArray();

    [Fact]
    public async Task Consecutive_runs_alternate_between_two_sign_ins_and_name_them()
    {
        var runner = Runner("one", "two");

        var names = new List<string?>();
        for (var i = 0; i < 3; i++)
        {
            names.Add((await RunAsync(runner)).SignIn);
        }

        Assert.Equal(["one", "two", "one"], names);
        Assert.Equal([Path.Combine(_dir, "one"), Path.Combine(_dir, "two"), Path.Combine(_dir, "one")], Folders());
    }

    [Fact]
    public async Task A_run_that_names_its_sign_in_uses_it_and_does_not_move_the_turn()
    {
        var runner = Runner("one", "two");

        var resumed = await RunAsync(runner, "two");
        var next = await RunAsync(runner);

        Assert.Equal("two", resumed.SignIn);
        Assert.Equal("one", next.SignIn);
        Assert.Equal([Path.Combine(_dir, "two"), Path.Combine(_dir, "one")], Folders());
    }

    [Fact]
    public async Task A_sign_in_that_was_removed_fails_the_run_without_starting_it()
    {
        var runner = Runner("one", "two");

        var result = await RunAsync(runner, "gone");

        Assert.False(result.Succeeded);
        Assert.Contains("\"gone\"", result.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Seen));
    }

    [Fact]
    public async Task With_no_sign_in_added_the_run_is_the_default_one_and_the_folder_is_left_as_it_is()
    {
        var runner = Runner();

        var result = await RunAsync(runner);

        Assert.Equal("default", result.SignIn);
        Assert.DoesNotContain(Path.Combine(_dir, "one"), File.ReadAllText(Seen), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_usage_limit_takes_only_that_sign_in_out_and_the_run_starts_again_on_the_other()
    {
        var runner = Failing("one", "one", "two");

        var result = await RunAsync(runner);
        var next = await RunAsync(runner);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("two", result.SignIn);
        Assert.Equal("two", next.SignIn);
        Assert.Equal([Path.Combine(_dir, "one"), Path.Combine(_dir, "two"), Path.Combine(_dir, "two")], Folders());
        var rotation = runner.Options.SignIns!;
        Assert.True(rotation.Out().ContainsKey("one"));
        Assert.False(rotation.Out()["one"].LostLogin);
        Assert.True(rotation.AnyAvailable());
    }

    [Fact]
    public async Task A_lost_login_takes_that_sign_in_out_until_a_person_signs_in_again()
    {
        var runner = FailingWith("one", LostLoginJson, "one", "two");

        var result = await RunAsync(runner);
        await RunAsync(runner);

        Assert.Equal("two", result.SignIn);
        var rotation = runner.Options.SignIns!;
        Assert.True(rotation.Out()["one"].LostLogin);
        Assert.Equal(2, Folders().Count(f => f.EndsWith("two", StringComparison.Ordinal)));
        rotation.ClearLostLogin("one");
        Assert.Empty(rotation.Out());
    }

    [Fact]
    public async Task A_resumed_run_that_hits_the_limit_stays_on_its_sign_in_and_is_not_moved()
    {
        var runner = Failing("one", "one", "two");
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var request = TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")) with { SignIn = "one", SessionId = Guid.NewGuid().ToString(), ResumeSession = true };

        var result = await runner.RunAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.True(result.SignIn == "one", result.Error);
        Assert.Single(Folders());
        Assert.True(runner.Options.SignIns!.Out().ContainsKey("one"));
    }

    /// <summary>Wraps the fake claude so that, when it starts, the session named by --session-id exists in <paramref name="configFolder"/> (as Claude Code would write it), next to an unrelated session.</summary>
    private static ClaudeCodeRunner Seeding(ClaudeCodeRunner runner, string configFolder, string other, Action<string>? seen = null, string? defaultFolder = null)
    {
        var original = runner.Options.ConfigureProcess!;
        return new ClaudeCodeRunner(runner.Options with
        {
            GetEnvironmentVariable = name => name == "CLAUDE_CONFIG_DIR" ? defaultFolder ?? configFolder : null,
            ConfigureProcess = info =>
            {
                var given = info.ArgumentList.ToList();
                string id = given[given.IndexOf("--session-id") + 1];
                seen?.Invoke(id);
                foreach (string session in new[] { id, other })
                {
                    string slug = Path.Combine(configFolder, "projects", "slug");
                    Directory.CreateDirectory(Path.Combine(slug, session, "tool-results"));
                    File.WriteAllText(Path.Combine(slug, session + ".jsonl"), "{}");
                    File.WriteAllText(Path.Combine(slug, session, "tool-results", "a.txt"), "x");
                }

                original(info);
            },
        });
    }

    private static string Slug(string configFolder) => Path.Combine(configFolder, "projects", "slug");

    [Fact]
    public async Task A_run_without_a_session_id_deletes_its_own_session_in_the_sign_in_folder_and_no_other()
    {
        string folder = Path.Combine(_dir, "one");
        string other = Guid.NewGuid().ToString();
        string? id = null;
        string fallback = Path.Combine(_dir, "default-config");
        var runner = Seeding(Runner("one"), folder, other, s =>
        {
            // The same id in the default folder: it must stay, the run used the sign-in's folder.
            id = s;
            Directory.CreateDirectory(Slug(fallback));
            File.WriteAllText(Path.Combine(Slug(fallback), s + ".jsonl"), "{}");
        }, fallback);

        var result = await RunAsync(runner);

        Assert.True(result.Succeeded, result.Error);
        Assert.NotNull(id);
        Assert.False(File.Exists(Path.Combine(Slug(folder), id + ".jsonl")));
        Assert.False(Directory.Exists(Path.Combine(Slug(folder), id!)));
        Assert.True(File.Exists(Path.Combine(Slug(folder), other + ".jsonl")));
        Assert.True(Directory.Exists(Path.Combine(Slug(folder), other, "tool-results")));
        Assert.True(File.Exists(Path.Combine(Slug(fallback), id + ".jsonl")));
    }

    [Fact]
    public async Task A_run_without_a_sign_in_deletes_its_own_session_in_the_default_config_folder()
    {
        string folder = Path.Combine(_dir, "default-config");
        string other = Guid.NewGuid().ToString();
        string? id = null;
        var runner = Seeding(Runner(), folder, other, s => id = s);

        var result = await RunAsync(runner);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(File.Exists(Path.Combine(Slug(folder), id + ".jsonl")));
        Assert.False(Directory.Exists(Path.Combine(Slug(folder), id!)));
        Assert.True(File.Exists(Path.Combine(Slug(folder), other + ".jsonl")));
    }

    [Fact]
    public async Task A_run_with_a_session_id_from_its_caller_keeps_that_session()
    {
        string folder = Path.Combine(_dir, "one");
        string kept = Guid.NewGuid().ToString();
        string other = Guid.NewGuid().ToString();
        var runner = Seeding(Runner("one"), folder, other);
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var request = TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")) with { SessionId = kept };

        var result = await runner.RunAsync(request, CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(File.Exists(Path.Combine(Slug(folder), kept + ".jsonl")));
        Assert.True(Directory.Exists(Path.Combine(Slug(folder), kept, "tool-results")));
        Assert.True(File.Exists(Path.Combine(Slug(folder), other + ".jsonl")));
    }

    [Fact]
    public async Task When_every_sign_in_is_at_its_limit_the_failure_is_returned_and_the_earliest_reset_is_known()
    {
        var runner = Failing("one", "one", "two");
        var rotation = runner.Options.SignIns!;
        rotation.MarkLimited("two", DateTimeOffset.UtcNow.AddHours(30), UsageLimit.Reason);

        var result = await RunAsync(runner);

        Assert.False(result.Succeeded);
        Assert.False(rotation.AnyAvailable());
        Assert.NotNull(rotation.EarliestReset());
        Assert.True(rotation.EarliestReset() < DateTimeOffset.UtcNow.AddHours(30));
    }

    private const string PlanEndedJson = """{"type":"result","subtype":"success","is_error":true,"terminal_reason":"api_error","result":"Claude Code can't use your Claude subscription, usually because your plan has ended or a payment is past due · Pay or renew at https://example.test/billing"}""";

    [Fact]
    public async Task An_ended_plan_takes_only_that_sign_in_out_and_the_run_starts_again_at_once_on_the_other()
    {
        var runner = FailingWith("one", PlanEndedJson, "one", "two");

        var result = await RunAsync(runner);
        var next = await RunAsync(runner);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("two", result.SignIn);
        Assert.Equal("two", next.SignIn);
        Assert.Equal([Path.Combine(_dir, "one"), Path.Combine(_dir, "two"), Path.Combine(_dir, "two")], Folders());
        var mark = Assert.Single(runner.Options.SignIns!.Out().Values);
        Assert.Equal(("one", true, false), (mark.Name, mark.PlanEnded, mark.LostLogin));
    }

    [Theory]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"terminal_reason":"api_error","result":"API Error: 500 Internal server error"}""")]
    [InlineData("""{"type":"result","subtype":"success","is_error":true,"result":"The test log says: Claude Code can't use your Claude subscription, usually because your plan has ended"}""")]
    public async Task An_ordinary_api_error_or_an_error_that_quotes_the_sentence_takes_no_sign_in_out(string json)
    {
        var runner = FailingWith("one", json, "one", "two");

        var result = await RunAsync(runner);

        Assert.False(result.Succeeded);
        Assert.Equal(AgentFailureKind.Other, result.Kind);
        Assert.Single(Folders());
        Assert.Empty(runner.Options.SignIns!.Out());
    }

    [Fact]
    public async Task A_good_answer_that_starts_with_the_sentence_is_a_good_answer()
    {
        var runner = FailingWith("one", PlanEndedJson.Replace("\"is_error\":true", "\"is_error\":false", StringComparison.Ordinal), "one", "two");

        var result = await RunAsync(runner);

        Assert.True(result.Succeeded, result.Error);
        Assert.Empty(runner.Options.SignIns!.Out());
    }
}
