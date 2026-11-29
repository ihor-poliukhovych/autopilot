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
}
