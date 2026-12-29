using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>
/// The sign-in, the account check and the agent runs must read the same stored sign-in. A shell stands in for
/// <c>claude</c>: it is started the way the check starts it and prints the environment it got.
/// </summary>
[Collection(Autopilot.TestSupport.ProcessStateCollection.Name)]
public sealed class ClaudeAccountEnvironmentTests
{
    [Theory]
    [InlineData("CLAUDE_CONFIG_DIR")]
    [InlineData("CLAUDE_SECURESTORAGE_CONFIG_DIR")]
    [InlineData("USER")]
    [InlineData("LOGNAME")]
    public async Task The_account_check_starts_claude_with_what_says_where_the_sign_in_is(string name)
    {
        var before = Environment.GetEnvironmentVariable(name);
        var value = "stand-in-" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, value);
        try
        {
            var (shell, arguments) = OperatingSystem.IsWindows()
                ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/c", "set" })
                : ("/bin/sh", new[] { "-c", "env" });

            var result = await ClaudeAuth.RunClaudeAsync(shell, arguments, TimeSpan.FromMinutes(1), default);

            Assert.Contains($"{name}={value}", result.StandardOutput);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, before);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("work-sign-in")]
    public async Task The_account_check_starts_claude_with_auto_memory_off(string? configFolder)
    {
        var (shell, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/c", "set" })
            : ("/bin/sh", new[] { "-c", "env" });

        var result = await ClaudeAuth.RunClaudeAsync(shell, arguments, TimeSpan.FromMinutes(1), default, configFolder);

        var lines = result.StandardOutput.ReplaceLineEndings("\n").Split('\n');
        Assert.Contains("CLAUDE_CODE_DISABLE_AUTO_MEMORY=1", lines);
        if (configFolder is not null)
        {
            Assert.Contains($"CLAUDE_CONFIG_DIR={configFolder}", lines);
        }
    }

    [Theory]
    [InlineData("CLAUDE_CONFIG_DIR")]
    [InlineData("CLAUDE_SECURESTORAGE_CONFIG_DIR")]
    [InlineData("USER")]
    [InlineData("LOGNAME")]
    public void An_agent_run_gets_what_says_where_the_sign_in_is(string name)
    {
        var environment = new Dictionary<string, string?> { [name] = "value", ["SOME_SECRET"] = "s" };

        ClaudeEnvironment.Apply(environment);

        Assert.Equal([name], environment.Keys);
    }

    [Theory]
    [InlineData("CLAUDE_CONFIG_DIR")]
    [InlineData("CLAUDE_SECURESTORAGE_CONFIG_DIR")]
    public void Build_and_test_commands_do_not_get_the_place_of_the_sign_in(string name) =>
        Assert.False(ChildEnvironment.IsAllowed(name));

    [Fact]
    public async Task The_real_call_of_the_check_loads_no_settings_files_like_an_agent_run()
    {
        var file = Path.Combine(Path.GetTempPath(), "fake-claude-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, string.Empty);
        var calls = new List<IReadOnlyList<string>>();

        await ClaudeAuth.StatusAsync(file, default, (_, arguments, _, _) =>
        {
            calls.Add(arguments);
            var text = arguments[0] == "auth" ? """{ "loggedIn": true }""" : """{"type":"result","is_error":false,"result":"OK"}""";
            return Task.FromResult(new ProcessResult(0, text, string.Empty, text, false, TimeSpan.Zero));
        });

        var probe = calls[1].ToList();
        var at = probe.IndexOf("--setting-sources");
        Assert.True(at >= 0, "the real call has no --setting-sources");
        Assert.Equal(string.Empty, probe[at + 1]);
    }
}

/// <summary>The version check starts claude like an agent run and keeps only a successful answer.</summary>
[Collection(Autopilot.TestSupport.ProcessStateCollection.Name)]
public sealed class ClaudeVersionProbeTests
{
    private static (string Shell, string[] Env) EnvCommand() => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "set"])
        : ("/bin/sh", ["-c", "env"]);

    [Fact]
    public async Task The_version_check_starts_claude_with_the_allowed_variables_only_and_auto_memory_off()
    {
        string[] names = ["AUTOPILOT_PROBE_SECRET", "ANTHROPIC_MODEL", "PROBE_NOT_ALLOWED", "PROBE_PASSED"];
        var before = names.Select(Environment.GetEnvironmentVariable).ToArray();
        foreach (var name in names)
        {
            Environment.SetEnvironmentVariable(name, "probe-value");
        }

        Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_AUTO_MEMORY", "0");
        try
        {
            var (shell, args) = EnvCommand();

            var output = await new ClaudeVersionProbe(["PROBE_PASSED"], args).ReadAsync(shell, null, default);

            var lines = output!.ReplaceLineEndings("\n").Split('\n');
            Assert.Contains("PROBE_PASSED=probe-value", lines);
            Assert.Contains("CLAUDE_CODE_DISABLE_AUTO_MEMORY=1", lines);
            Assert.DoesNotContain(lines, l => l.StartsWith("AUTOPILOT_PROBE_SECRET=", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.StartsWith("ANTHROPIC_MODEL=", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.StartsWith("PROBE_NOT_ALLOWED=", StringComparison.Ordinal));
        }
        finally
        {
            for (var i = 0; i < names.Length; i++)
            {
                Environment.SetEnvironmentVariable(names[i], before[i]);
            }

            Environment.SetEnvironmentVariable("CLAUDE_CODE_DISABLE_AUTO_MEMORY", null);
        }
    }

    [Fact]
    public async Task A_failed_or_cancelled_version_check_is_asked_again_and_only_an_answer_is_kept()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The counting script is a POSIX shell script; the environment test above runs everywhere.
        }

        var log = Path.Combine(Path.GetTempPath(), "version-probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Fails on its first start, answers from the second one on, and counts every start.
            string script = $"echo x >> '{log}'; if [ \"$(wc -l < '{log}')\" -ge 2 ]; then echo 2.1.400; else exit 1; fi";
            var probe = new ClaudeVersionProbe(null, ["-c", script]);
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            Assert.Null(await probe.ReadAsync("/bin/sh", null, cancelled.Token));
            Assert.Null(await probe.ReadAsync("/bin/sh", null, default));
            Assert.Contains("2.1.400", await probe.ReadAsync("/bin/sh", null, default));
            Assert.Contains("2.1.400", await probe.ReadAsync("/bin/sh", null, default));

            // The cancelled call started nothing, the failed one and the answered one did, the last answer came from the cache.
            Assert.Equal(2, File.ReadAllLines(log).Length);
        }
        finally
        {
            File.Delete(log);
        }
    }

    [Fact]
    public async Task An_unexpected_exception_is_no_answer_and_is_not_kept()
    {
        var probe = new ClaudeVersionProbe(null, ["-c", "echo 2.1.400"]);

        Assert.Null(await probe.ReadAsync("bad\0name", null, default));
        Assert.Null(await probe.ReadAsync("no-such-claude-" + Guid.NewGuid().ToString("N"), null, default));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("2.1.400", await probe.ReadAsync("/bin/sh", null, default));
        }
    }
}

/// <summary>The command that signs in for the agents, and what the tool says when a sign-in is not seen.</summary>
public sealed class ClaudeAccountSetupTests
{
    private static Func<string, string?> Variables(string? configDir = null) =>
        name => name == "CLAUDE_CONFIG_DIR" ? configDir : null;

    [Theory]
    [InlineData(ClaudeAuth.LoginPlatform.MacOs)]
    [InlineData(ClaudeAuth.LoginPlatform.Linux)]
    public void Without_a_config_folder_the_command_clears_the_one_a_shell_profile_may_set(ClaudeAuth.LoginPlatform platform) =>
        Assert.Equal(
            "env -u CLAUDE_CONFIG_DIR -u CLAUDE_SECURESTORAGE_CONFIG_DIR '/opt/bin/claude' auth login",
            ClaudeAuth.SignInCommand("/opt/bin/claude", platform, Variables()));

    [Fact]
    public void With_a_config_folder_the_command_sets_the_same_one() =>
        Assert.Equal(
            "env -u CLAUDE_SECURESTORAGE_CONFIG_DIR CLAUDE_CONFIG_DIR='/Users/a/my claude' '/Users/a/it'\\''s/claude' auth login",
            ClaudeAuth.SignInCommand("/Users/a/it's/claude", ClaudeAuth.LoginPlatform.MacOs, Variables("/Users/a/my claude")));

    [Fact]
    public void On_Windows_the_command_is_PowerShell()
    {
        Assert.Equal(
            @"$env:CLAUDE_CONFIG_DIR=$null; $env:CLAUDE_SECURESTORAGE_CONFIG_DIR=$null; & 'C:\npm\claude.exe' auth login",
            ClaudeAuth.SignInCommand(@"C:\npm\claude.exe", ClaudeAuth.LoginPlatform.Windows, Variables()));
        Assert.StartsWith(
            @"$env:CLAUDE_CONFIG_DIR='D:\it''s'; ",
            ClaudeAuth.SignInCommand(@"C:\npm\claude.exe", ClaudeAuth.LoginPlatform.Windows, Variables(@"D:\it's")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void The_default_config_folder_is_in_the_home_folder(string? configured)
    {
        var setup = ClaudeAuth.Setup("no-such-program-" + Guid.NewGuid().ToString("N"), ClaudeAuth.LoginPlatform.Linux, Variables(configured), "home");

        Assert.Null(setup.Executable);
        Assert.Null(setup.ConfigFolderVariable);
        Assert.Equal(Path.Combine("home", ".claude"), setup.ConfigFolder);
    }

    [Fact]
    public void A_set_config_folder_is_named_with_its_variable()
    {
        var setup = ClaudeAuth.Setup("claude", ClaudeAuth.LoginPlatform.Linux, Variables("/data/claude"), "home");

        Assert.Equal("/data/claude", setup.ConfigFolder);
        Assert.Equal("CLAUDE_CONFIG_DIR", setup.ConfigFolderVariable);
        Assert.Contains("\"/data/claude\" (from CLAUDE_CONFIG_DIR where Autopilot runs)", setup.Explain());
    }

    private static Autopilot.Core.AgentRunResult Failed(string error) =>
        new(false, string.Empty, null, 1, Autopilot.Core.TokenUsage.Zero, TimeSpan.Zero, null, error);

    [Fact]
    public void A_not_signed_in_run_says_which_program_and_config_folder_it_used()
    {
        const string error = "Claude Code reported an error (success, api_error): Not logged in · Please run /login";

        var result = ClaudeCodeRunner.ExplainSignIn(Failed(error), "/opt/bin/claude");

        Assert.StartsWith(error + ". The agent started \"", result.Error);
        Assert.Contains("with the config folder", result.Error);
        Assert.Contains("auth login", result.Error);
        // The pool still reads it as a lost sign-in, not as a usage limit.
        Assert.Equal(
            Autopilot.Core.Evals.InfrastructureErrors.Classify(error),
            Autopilot.Core.Evals.InfrastructureErrors.Classify(result.Error));
    }

    [Theory]
    [InlineData("Claude Code reported an error: You've hit your 5-hour limit · resets 7pm")]
    [InlineData("Claude Code did not finish within 00:30:00 and was stopped.")]
    public void Any_other_error_stays_as_it_was(string error) =>
        Assert.Equal(error, ClaudeCodeRunner.ExplainSignIn(Failed(error), "claude").Error);
}
