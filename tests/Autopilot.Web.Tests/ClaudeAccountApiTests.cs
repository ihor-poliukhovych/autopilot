using System.Net;

namespace Autopilot.Web.Tests;

/// <summary>The Claude Code account block of the Settings page: reading the sign-in and opening a new one.</summary>
public sealed class ClaudeAccountApiTests
{
    [Fact]
    public async Task The_account_shows_the_email_and_plan_and_no_token()
    {
        await using var ui = new UiFixture();

        var (status, body) = await ui.GetAsync("/api/claude/account");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("loggedIn").GetBoolean());
        Assert.Equal("first@example.com", body.GetProperty("email").GetString());
        Assert.Equal("max_5x", body.GetProperty("plan").GetString());
        Assert.DoesNotContain("token", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sign_in_again_opens_the_login_once()
    {
        await using var ui = new UiFixture();

        var (status, body) = await ui.SendAsync(HttpMethod.Post, "/api/claude/login", new { });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("started").GetBoolean());
        Assert.Equal("claude auth login", body.GetProperty("command").GetString());
        Assert.Equal(1, ui.ClaudeAccount.LoginCalls);
    }

    [Fact]
    public async Task Without_an_account_reader_both_calls_say_why()
    {
        await using var ui = new UiFixture(withClaudeAccount: false);

        var (_, account) = await ui.GetAsync("/api/claude/account");
        var (_, login) = await ui.SendAsync(HttpMethod.Post, "/api/claude/login", new { });

        Assert.False(account.GetProperty("loggedIn").GetBoolean());
        Assert.False(string.IsNullOrEmpty(account.GetProperty("problem").GetString()));
        Assert.False(login.GetProperty("started").GetBoolean());
    }

    [Fact]
    public void The_settings_page_has_the_account_group()
    {
        var settings = WwwrootFiles.Read("js/settings.js");
        var account = WwwrootFiles.Read("js/claudeaccount.js");

        Assert.Contains("{ id: 'claude', title: 'Claude Code account'", settings);
        Assert.Contains("post('/claude/login')", account);
        Assert.Contains("get('/claude/account')", account);
    }

    [Fact]
    public void An_account_pause_offers_the_sign_in_on_the_pool_page_and_in_the_inbox()
    {
        Assert.Contains("status.pause.accountProblem ? signInButton('sm')", WwwrootFiles.Read("js/pool.js"));
        Assert.Contains("pause.accountProblem ? signInButton('primary sm', 'Sign in again')", WwwrootFiles.Read("js/inbox.js"));
    }

    [Fact]
    public async Task A_sign_in_that_cannot_start_returns_the_command_and_the_reason()
    {
        await using var ui = new UiFixture();
        ui.ClaudeAccount.Login = new ClaudeLoginStart(false, "claude auth login", "Terminal could not be opened.");

        var (_, body) = await ui.SendAsync(HttpMethod.Post, "/api/claude/login", new { });

        Assert.False(body.GetProperty("started").GetBoolean());
        Assert.Equal("claude auth login", body.GetProperty("command").GetString());
        Assert.Equal("Terminal could not be opened.", body.GetProperty("problem").GetString());
    }

    [Fact]
    public async Task A_background_sign_in_returns_the_page_to_open()
    {
        await using var ui = new UiFixture();
        ui.ClaudeAccount.Login = new ClaudeLoginStart(true, "claude auth login", null, "https://claude.ai/oauth/authorize?x=1", "Open the sign-in page.");

        var (_, body) = await ui.SendAsync(HttpMethod.Post, "/api/claude/login", new { });

        Assert.Equal("https://claude.ai/oauth/authorize?x=1", body.GetProperty("url").GetString());
    }

    [Fact]
    public async Task A_profile_without_a_working_agent_call_is_shown_as_not_signed_in()
    {
        await using var ui = new UiFixture();
        ui.ClaudeAccount.Status = new ClaudeAccountView(false, "first@example.com", "max", "max_5x", "The profile says signed in, but a real call failed: Not logged in");

        var (_, body) = await ui.GetAsync("/api/claude/account");

        Assert.False(body.GetProperty("loggedIn").GetBoolean());
        Assert.Contains("Not logged in", body.GetProperty("problem").GetString());
    }

    [Theory]
    [InlineData("Claude Code reported an error (success, api_error): Not logged in - Please run /login")]
    [InlineData("Please run /login")]
    [InlineData("not logged in")]
    public void A_not_logged_in_agent_failure_maps_to_the_not_signed_in_state(string text)
    {
        var reason = Autopilot.Core.Evals.InfrastructureErrors.Classify(text);

        Assert.NotNull(reason);
        Assert.True(Autopilot.Core.Evals.InfrastructureErrors.IsAccountProblem(reason));
    }

    [Fact]
    public void A_failed_run_that_is_not_about_sign_in_does_not_map_to_it()
    {
        Assert.False(Autopilot.Core.Evals.InfrastructureErrors.IsAccountProblem(
            Autopilot.Core.Evals.InfrastructureErrors.Classify("The build failed with 3 errors")));
    }

    [Fact]
    public void Settings_and_the_task_page_show_the_sign_in_button_for_a_run_failure()
    {
        var account = WwwrootFiles.Read("js/claudeaccount.js");

        Assert.Contains("export function poolSignInProblem", account);
        Assert.Contains("failure.append(notSignedInBanner(", account);
        Assert.Contains("claudeAccountBlock(key)", WwwrootFiles.Read("js/settings.js"));
        Assert.Contains("m.notSignedInBanner(message)", WwwrootFiles.Read("js/pipeline.js"));
    }

    [Fact]
    public void The_page_shows_the_copy_box_the_sign_in_page_and_the_task_page_banner()
    {
        var account = WwwrootFiles.Read("js/claudeaccount.js");

        Assert.Contains("'Open the sign-in page'", account);
        Assert.Contains("commandBox(start.command", account);
        Assert.Contains("press Check again", account);
        Assert.Contains("notSignedInBanner(signedOut)", WwwrootFiles.Read("js/taskedit-triage.js"));
    }
}
