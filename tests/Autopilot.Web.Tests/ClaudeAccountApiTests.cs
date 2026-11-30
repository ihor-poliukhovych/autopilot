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
}
