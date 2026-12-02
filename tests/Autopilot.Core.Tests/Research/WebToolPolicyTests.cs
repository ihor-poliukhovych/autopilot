using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Research;

public class WebToolPolicyTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "wt-research");

    private static ToolPolicy ResearchPolicy(params string[] tools) => new(
        AgentRole.Research,
        Root,
        tools.Length > 0 ? tools : RoleConfig.ResearchDefault.AllowedTools,
        [],
        [],
        [],
        40,
        Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "counter-research"));

    private static PolicyDecision Eval(string tool, object input, ToolPolicy? policy = null) =>
        ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonSerializer.SerializeToElement(input)), policy ?? ResearchPolicy(), 1);

    [Theory]
    [InlineData("https://docs.github.com/en/actions")]
    [InlineData("https://github.com/mattpocock/sandcastle")]
    [InlineData("https://8.8.8.8/")]
    public void A_public_https_address_can_be_fetched(string url)
    {
        Assert.True(Eval("WebFetch", new { url, prompt = "summarize" }).Allowed);
    }

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("ftp://example.com/file")]
    [InlineData("file:///C:/secrets.txt")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("https://example.com:8443/")]
    [InlineData("https://localhost/")]
    [InlineData("https://intranet/")]
    [InlineData("https://printer.local/")]
    [InlineData("https://build.internal/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://10.0.0.5/")]
    [InlineData("https://172.16.1.1/")]
    [InlineData("https://192.168.1.1/")]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://[fd00::1]/")]
    [InlineData("not an address")]
    public void An_address_that_is_not_a_public_https_page_is_denied(string url)
    {
        Assert.False(Eval("WebFetch", new { url, prompt = "x" }).Allowed);
    }

    [Fact]
    public void A_search_needs_a_short_query()
    {
        Assert.True(Eval("WebSearch", new { query = "claude code hooks exit code 2" }).Allowed);
        Assert.False(Eval("WebSearch", new { query = "" }).Allowed);
        Assert.False(Eval("WebSearch", new { query = new string('a', 401) }).Allowed);
    }

    [Theory]
    [InlineData("WebFetch")]
    [InlineData("WebSearch")]
    public void A_role_without_the_web_tools_is_denied_them(string tool)
    {
        var decision = Eval(tool, new { url = "https://example.com/", query = "x" }, ResearchPolicy("Read", "Grep"));

        Assert.False(decision.Allowed);
    }

    [Theory]
    [InlineData("Bash", "git status")]
    [InlineData("Write", "x.md")]
    [InlineData("Edit", "x.md")]
    public void The_research_role_is_denied_the_shell_and_every_write(string tool, string value)
    {
        var decision = Eval(tool, new { command = value, file_path = value });

        Assert.False(decision.Allowed);
    }
}
