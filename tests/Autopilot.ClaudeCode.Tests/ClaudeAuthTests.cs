using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>The JSON of <c>claude auth status</c> (Claude Code 2.1.331), with the account anonymised.</summary>
public class ClaudeAuthTests
{
    private const string SignedIn = """
        {
          "loggedIn": true,
          "authMethod": "claude.ai",
          "apiProvider": "firstParty",
          "configDirectory": "C:\\Users\\someone\\.claude",
          "loginExpiresAt": "2026-12-18T00:12:56.047Z",
          "email": "someone@example.com",
          "orgId": "00000000-0000-0000-0000-000000000000",
          "orgName": "someone@example.com's Organization",
          "subscriptionType": "max",
          "storedClaudeAiLogin": true,
          "planTier": "max_5x"
        }
        """;

    [Fact]
    public void A_signed_in_account_keeps_only_email_and_plan()
    {
        var status = ClaudeAuth.Parse(SignedIn, 0);

        Assert.Equal(new ClaudeAuthStatus(true, "someone@example.com", "max", "max_5x", null), status);
    }

    [Fact]
    public void A_signed_out_account_says_so()
    {
        var status = ClaudeAuth.Parse("""{ "loggedIn": false, "authMethod": "none" }""", 1);

        Assert.False(status.LoggedIn);
        Assert.Null(status.Email);
        Assert.Equal("Claude Code is not signed in on this computer.", status.Problem);
    }

    [Fact]
    public void Text_that_is_not_the_status_json_becomes_the_problem()
    {
        var status = ClaudeAuth.Parse("error: unknown command 'auth'\nmore", 1);

        Assert.False(status.LoggedIn);
        Assert.Equal("error: unknown command 'auth'", status.Problem);
    }

    [Fact]
    public void No_output_names_the_exit_code()
    {
        Assert.Contains("exit code 3", ClaudeAuth.Parse("", 3).Problem);
    }

    private const string StatusSignedIn = """{ "loggedIn": true, "email": "user@example.com", "subscriptionType": "pro" }""";
    private const string NotLoggedInCall = """{"type":"result","subtype":"success","is_error":true,"result":"Not logged in · Please run /login"}""";
    private const string GoodCall = """{"type":"result","subtype":"success","is_error":false,"result":"OK"}""";

    private static ProcessResult Output(string stdout, int exit = 0) =>
        new(exit, stdout, string.Empty, stdout, false, TimeSpan.Zero);

    /// <summary>A file that exists, so the resolver finds "the claude command"; the fake command never starts it.</summary>
    private static string FakeClaudeFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "fake-claude-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, string.Empty);
        return path;
    }

    private sealed class FakeClaude(string status, string call, int callExit = 0)
    {
        public List<string> Calls { get; } = [];

        public Task<ProcessResult> Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
        {
            Calls.Add(string.Join(' ', arguments));
            return Task.FromResult(arguments[0] == "auth" ? Output(status) : Output(call, callExit));
        }
    }

    [Fact]
    public async Task Signed_in_only_when_the_real_call_works()
    {
        var fake = new FakeClaude(StatusSignedIn, GoodCall);

        var status = await ClaudeAuth.StatusAsync(FakeClaudeFile(), default, fake.Run);

        Assert.True(status.LoggedIn);
        Assert.Equal("user@example.com", status.Email);
        Assert.Equal(2, fake.Calls.Count);
        Assert.StartsWith("-p ", fake.Calls[1]);
    }

    [Fact]
    public async Task A_profile_that_says_signed_in_is_not_signed_in_when_the_real_call_says_not_logged_in()
    {
        var fake = new FakeClaude(StatusSignedIn, NotLoggedInCall);

        var status = await ClaudeAuth.StatusAsync(FakeClaudeFile(), default, fake.Run);

        Assert.False(status.LoggedIn);
        Assert.Contains("Not logged in", status.Problem);
        Assert.Contains("/login", status.Problem);
    }

    [Fact]
    public async Task A_sign_in_whose_plan_ended_says_so_and_not_that_it_is_signed_out()
    {
        var fake = new FakeClaude(StatusSignedIn, """{"type":"result","subtype":"success","is_error":true,"result":"Claude Code can't use your Claude subscription, usually because your plan has ended or a payment is past due"}""");

        var status = await ClaudeAuth.StatusAsync(FakeClaudeFile(), default, fake.Run);

        Assert.False(status.LoggedIn);
        Assert.True(status.PlanEnded);
        Assert.StartsWith(Autopilot.Core.Evals.PlanEnded.Reason, status.Problem);
    }

    [Fact]
    public async Task A_signed_out_status_makes_no_real_call()
    {
        var fake = new FakeClaude("""{ "loggedIn": false }""", GoodCall);

        var status = await ClaudeAuth.StatusAsync(FakeClaudeFile(), default, fake.Run);

        Assert.False(status.LoggedIn);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task A_failing_exit_code_with_plain_text_is_the_problem()
    {
        var fake = new FakeClaude(StatusSignedIn, "Error: boom\nmore", 1);

        var status = await ClaudeAuth.StatusAsync(FakeClaudeFile(), default, fake.Run);

        Assert.False(status.LoggedIn);
        Assert.Contains("Error: boom", status.Problem);
    }

    [Fact]
    public async Task A_missing_claude_is_reported_without_any_call()
    {
        var fake = new FakeClaude(StatusSignedIn, GoodCall);

        var status = await ClaudeAuth.StatusAsync(Path.Combine(Path.GetTempPath(), "no-such-claude-" + Guid.NewGuid().ToString("N")), default, fake.Run);

        Assert.False(status.LoggedIn);
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public void The_real_call_runs_in_the_agent_environment()
    {
        Assert.Contains("ANTHROPIC_API_KEY", ClaudeEnvironment.RemovedVariables);
        Assert.True(Autopilot.Core.Process.ChildEnvironment.IsNeverPassed("ANTHROPIC_API_KEY"));
    }

    private sealed class FakeLauncher(string? windowProblem = null, string? terminalProblem = null, ClaudeAuth.LoginResult? job = null) : ClaudeAuth.ILoginLauncher
    {
        public List<string> Started { get; } = [];

        public List<string?> Folders { get; } = [];

        public string? OpenConsoleWindow(string executable, string? configFolder = null) { Started.Add("window"); Folders.Add(configFolder); return windowProblem; }

        public string? OpenMacTerminal(string executable, string? configFolder = null) { Started.Add("terminal"); Folders.Add(configFolder); return terminalProblem; }

        public ClaudeAuth.LoginResult StartBackgroundJob(string executable, string? configFolder = null)
        {
            Started.Add("job");
            Folders.Add(configFolder);
            return job ?? new ClaudeAuth.LoginResult(true, null, "https://claude.ai/oauth/authorize?x=1", "Open the sign-in page, sign in, then press Check again.");
        }
    }

    [Theory]
    [InlineData(ClaudeAuth.LoginPlatform.Windows, "window")]
    [InlineData(ClaudeAuth.LoginPlatform.MacOs, "terminal")]
    [InlineData(ClaudeAuth.LoginPlatform.Linux, "job")]
    public void The_login_of_a_sign_in_is_started_in_its_own_config_folder(ClaudeAuth.LoginPlatform platform, string expected)
    {
        var launcher = new FakeLauncher();

        var result = ClaudeAuth.StartLogin(FakeClaudeFile(), platform, launcher, configFolder: "/work/signins/account-1");

        Assert.True(result.Started);
        Assert.Equal([expected], launcher.Started);
        Assert.Equal(["/work/signins/account-1"], launcher.Folders);
    }

    [Fact]
    public void Without_a_folder_the_login_is_the_one_of_this_process()
    {
        var launcher = new FakeLauncher();

        ClaudeAuth.StartLogin(FakeClaudeFile(), ClaudeAuth.LoginPlatform.Windows, launcher);

        Assert.Equal([(string?)null], launcher.Folders);
    }

    [Fact]
    public void The_command_for_a_sign_in_folder_sets_the_folder_and_clears_the_secure_storage_variable()
    {
        var variable = ClaudeAuth.ForConfigFolder("/work/a b", name => name == "CLAUDE_SECURESTORAGE_CONFIG_DIR" ? "/elsewhere" : null);

        var windows = ClaudeAuth.SignInCommand("claude", ClaudeAuth.LoginPlatform.Windows, variable);
        var posix = ClaudeAuth.SignInCommand("claude", ClaudeAuth.LoginPlatform.Linux, variable);

        Assert.Contains("$env:CLAUDE_CONFIG_DIR='/work/a b'", windows);
        Assert.Contains("$env:CLAUDE_SECURESTORAGE_CONFIG_DIR=$null", windows);
        Assert.Contains("-u CLAUDE_SECURESTORAGE_CONFIG_DIR", posix);
        Assert.Contains("CLAUDE_CONFIG_DIR='/work/a b'", posix);
        Assert.DoesNotContain("/elsewhere", windows + posix);
    }

    [Fact]
    public void Windows_opens_a_console_window()
    {
        var launcher = new FakeLauncher();

        var result = ClaudeAuth.StartLogin(FakeClaudeFile(), ClaudeAuth.LoginPlatform.Windows, launcher);

        Assert.True(result.Started);
        Assert.Equal(["window"], launcher.Started);
    }

    [Fact]
    public void MacOs_opens_Terminal()
    {
        var launcher = new FakeLauncher();

        var result = ClaudeAuth.StartLogin(FakeClaudeFile(), ClaudeAuth.LoginPlatform.MacOs, launcher);

        Assert.True(result.Started);
        Assert.Equal(["terminal"], launcher.Started);
        Assert.Contains("Check again", result.Hint);
    }

    [Fact]
    public void MacOs_falls_back_to_the_background_job_when_Terminal_cannot_be_driven()
    {
        var launcher = new FakeLauncher(terminalProblem: "not allowed");

        var result = ClaudeAuth.StartLogin(FakeClaudeFile(), ClaudeAuth.LoginPlatform.MacOs, launcher);

        Assert.True(result.Started);
        Assert.Equal("https://claude.ai/oauth/authorize?x=1", result.Url);
        Assert.Equal(["terminal", "job"], launcher.Started);
    }

    [Fact]
    public void Linux_runs_a_background_job_that_shows_the_address()
    {
        var launcher = new FakeLauncher();

        var result = ClaudeAuth.StartLogin(FakeClaudeFile(), ClaudeAuth.LoginPlatform.Linux, launcher);

        Assert.True(result.Started);
        Assert.Equal("https://claude.ai/oauth/authorize?x=1", result.Url);
        Assert.Equal(["job"], launcher.Started);
    }

    [Fact]
    public void When_nothing_can_start_the_problem_is_returned_for_the_copy_box()
    {
        var launcher = new FakeLauncher(job: new ClaudeAuth.LoginResult(false, "could not start", null, null));

        var result = ClaudeAuth.StartLogin(FakeClaudeFile(), ClaudeAuth.LoginPlatform.Linux, launcher);

        Assert.False(result.Started);
        Assert.Equal("could not start", result.Problem);
        Assert.Equal("claude auth login", ClaudeAuth.LoginCommand);
    }

    [Theory]
    [InlineData("Visit https://claude.ai/oauth/authorize?code=true&client_id=1 to sign in", "https://claude.ai/oauth/authorize?code=true&client_id=1")]
    [InlineData("no address here", null)]
    public void The_sign_in_address_is_found_in_the_job_output(string line, string? expected) =>
        Assert.Equal(expected, ClaudeAuth.FindUrl(line));
}
