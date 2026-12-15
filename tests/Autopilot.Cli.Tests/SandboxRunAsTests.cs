using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Process;
using Autopilot.TestSupport;

namespace Autopilot.Cli.Tests;

/// <summary>sandbox.runAs: the gate starts build and test through a launcher, optionally as another Windows account.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class SandboxRunAsTests
{
    private static readonly Evidence NoEvidence = new("001", null, null, null);

    private sealed class RecordingLauncher(string name) : IProcessLauncher
    {
        public string Name { get; } = name;

        public List<ShellLaunch> Launches { get; } = [];

        public Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
        {
            lock (Launches)
            {
                Launches.Add(launch);
            }

            return Task.FromResult(new ProcessResult(0, "ok", string.Empty, "ok", false, TimeSpan.Zero));
        }
    }

    private sealed class FakeCredentialStore(Dictionary<string, string> entries, string? unavailable = null) : ICredentialStore
    {
        public string? UnavailableReason => unavailable;

        public string? Read(string target) => entries.GetValueOrDefault(target);
    }

    private static AutopilotConfig Config(string? runAs) => new()
    {
        Commands = new CommandsConfig { Build = "echo built", Test = "echo tested" },
        Sandbox = new SandboxConfig { RunAs = runAs },
    };

    private static async Task CollectAsync(AutopilotConfig config, IProcessLauncher? launcher, Func<string, IProcessLauncher>? factory)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.txt"] = "a" });
        var commit = await repo.Git.GetCommitAsync("main");
        await new GateFactsCollector(repo.Git, config, repo.WorktreeRoot) { Launcher = launcher, RunAsLauncherFactory = factory }
            .CollectAsync("001", commit, commit, NoEvidence, CancellationToken.None);
    }

    [Fact]
    public async Task Without_sandbox_run_as_the_gate_uses_the_default_launcher_for_build_and_test()
    {
        var defaultLauncher = new RecordingLauncher("default");

        await CollectAsync(Config(null), defaultLauncher, _ => throw new InvalidOperationException("the run-as launcher must not be made"));

        Assert.Contains(defaultLauncher.Launches, l => l.CommandLine == "echo built");
        Assert.Contains(defaultLauncher.Launches, l => l.CommandLine.StartsWith("echo tested", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_default_launcher_runs_the_command_as_the_current_user()
    {
        var result = await DefaultProcessLauncher.Instance.RunShellAsync(
            new ShellLaunch("echo hello", Path.GetTempPath(), TimeSpan.FromMinutes(2), null, null), CancellationToken.None);

        Assert.True(result.Succeeded, result.Output);
        Assert.Contains("hello", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_sandbox_run_as_the_gate_passes_build_and_test_to_the_run_as_launcher()
    {
        var defaultLauncher = new RecordingLauncher("default");
        var runAs = new RecordingLauncher("runas");
        string? account = null;

        await CollectAsync(Config("agent"), defaultLauncher, name =>
        {
            account = name;
            return runAs;
        });

        Assert.Equal("agent", account);
        Assert.Empty(defaultLauncher.Launches);
        Assert.Contains(runAs.Launches, l => l.CommandLine == "echo built");
        Assert.Contains(runAs.Launches, l => l.CommandLine.StartsWith("echo tested", StringComparison.Ordinal));
    }

    [Fact]
    public void The_run_as_launcher_account_is_the_configured_one()
    {
        Assert.Equal("agent", new RunAsProcessLauncher("agent", new FakeCredentialStore([])).Account);
    }

    [Fact]
    public void The_run_as_environment_holds_only_allow_listed_names_and_never_anthropic_or_autopilot()
    {
        var saved = (Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"), Environment.GetEnvironmentVariable("AUTOPILOT_WORKSPACE_X"), Environment.GetEnvironmentVariable("SECRET_TOKEN_X"));
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "k");
        Environment.SetEnvironmentVariable("AUTOPILOT_WORKSPACE_X", "w");
        Environment.SetEnvironmentVariable("SECRET_TOKEN_X", "s");
        try
        {
            var launch = new ShellLaunch("echo x", Path.GetTempPath(), null, GateFactsCollector.CommandEnvironment, null);

            var startInfo = RunAsProcessLauncher.CreateStartInfo(launch);

            var names = startInfo.Environment.Keys.ToList();
            Assert.NotEmpty(names);
            Assert.DoesNotContain(names, n => n.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, n => n.StartsWith("AUTOPILOT_", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, n => n.Equals("SECRET_TOKEN_X", StringComparison.OrdinalIgnoreCase));
            var gateNames = GateFactsCollector.CommandEnvironment.Keys;
            Assert.All(names, n => Assert.True(
                ChildEnvironment.IsAllowed(n) || gateNames.Contains(n, StringComparer.OrdinalIgnoreCase), $"{n} is not allow-listed"));
            Assert.DoesNotContain(names, n => RunAsProcessLauncher.PersonalNames.Contains(n, StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", saved.Item1);
            Environment.SetEnvironmentVariable("AUTOPILOT_WORKSPACE_X", saved.Item2);
            Environment.SetEnvironmentVariable("SECRET_TOKEN_X", saved.Item3);
        }
    }

    [Fact]
    public async Task A_missing_credential_stops_the_command_with_a_message_that_names_the_target_and_holds_no_password()
    {
        var launcher = new RunAsProcessLauncher("agent", new FakeCredentialStore([]));

        var result = await launcher.RunShellAsync(new ShellLaunch("echo x", Path.GetTempPath(), null, null, null), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("autopilot-sandbox/agent", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Doctor_reports_an_error_naming_the_target_when_the_credential_is_missing()
    {
        var check = DoctorCommand.SandboxCheck(Config("agent"), new FakeCredentialStore([]));

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Fail, check.Status);
        Assert.Contains("autopilot-sandbox/agent", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Doctor_is_ok_when_the_credential_exists_and_never_shows_the_password()
    {
        var check = DoctorCommand.SandboxCheck(Config("agent"), new FakeCredentialStore(new() { ["autopilot-sandbox/agent"] = "s3cret-pw" }));

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Ok, check.Status);
        Assert.DoesNotContain("s3cret-pw", check.Detail + check.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public void Doctor_says_why_when_there_is_no_credential_store_on_the_platform()
    {
        var check = DoctorCommand.SandboxCheck(Config("agent"), new FakeCredentialStore([], "Windows Credential Manager exists only on Windows"));

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Fail, check.Status);
        Assert.Contains("only on Windows", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Doctor_warns_that_the_sandbox_is_off_without_the_setting()
    {
        var check = DoctorCommand.SandboxCheck(Config(null), new FakeCredentialStore([]));

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal("sandbox", check.Name);
        Assert.Contains("sandbox.runAs is not set", check.Detail, StringComparison.Ordinal);
        Assert.Contains("fake profile", check.Detail, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(check.Fix));
    }

    [Fact]
    public void The_setting_is_read_from_json_and_an_empty_one_is_a_problem()
    {
        Assert.Equal("agent", ConfigLoader.Parse("""{ "sandbox": { "runAs": "agent" } }""").Sandbox.RunAs);
        Assert.Null(ConfigLoader.Parse("{}").Sandbox.RunAs);
        Assert.Contains(ConfigLoader.Validate(Config(" ")), p => p.StartsWith("sandbox.runAs", StringComparison.Ordinal));
    }
}
