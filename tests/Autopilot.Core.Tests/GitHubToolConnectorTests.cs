using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Autopilot.Core.Tools;

namespace Autopilot.Core.Tests;

public class GitHubToolConnectorTests
{
    private const string FakeToken = "ghp_FAKE_TOKEN_never_show_me_12345";
    private const string EnvVar = "AUTOPILOT_TEST_GITHUB_TOKEN";

    private sealed record Captured(HttpMethod Method, Uri? Uri, string? Authorization, string? Body);

    private sealed class FakeHandler(HttpStatusCode status, string responseBody) : HttpMessageHandler
    {
        public List<Captured> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new Captured(request.Method, request.RequestUri, request.Headers.Authorization?.ToString(), body));
            return new HttpResponseMessage(status) { Content = new StringContent(responseBody, Encoding.UTF8, "application/json") };
        }
    }

    private static (ToolRegistry Registry, FakeHandler Handler, List<ToolAuditEntry> Audit) Build(
        HttpStatusCode status, string response, string? token = FakeToken, bool enable = true)
    {
        var handler = new FakeHandler(status, response);
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.test/") };
        var audit = new List<ToolAuditEntry>();
        var registry = new ToolRegistry(new DelegateToolAuditSink(audit.Add));
        registry.AddConnector(new GitHubToolConnector("acme", "widgets", EnvVar, http,
            name => name == EnvVar ? token : null));
        if (enable)
        {
            registry.Enable(GitHubToolConnector.CreateIssueTool);
            registry.Enable(GitHubToolConnector.AddLabelsTool);
        }

        return (registry, handler, audit);
    }

    private static string AuditText(IEnumerable<ToolAuditEntry> audit) =>
        string.Join("\n", audit.Select(a => a.ToString()));

    [Fact]
    public void Both_tools_are_write_tier_and_disabled_by_default()
    {
        var (r, _, _) = Build(HttpStatusCode.OK, "{}", enable: false);
        Assert.Equal(ToolTier.Write, r.List().Single(t => t.Name == GitHubToolConnector.CreateIssueTool).Tier);
        Assert.Equal(ToolTier.Write, r.List().Single(t => t.Name == GitHubToolConnector.AddLabelsTool).Tier);
        Assert.False(r.IsEnabled(GitHubToolConnector.CreateIssueTool));
        Assert.False(r.IsEnabled(GitHubToolConnector.AddLabelsTool));
    }

    [Fact]
    public async Task Disabled_tool_sends_no_request_and_is_audited()
    {
        var (r, h, audit) = Build(HttpStatusCode.Created, "{}", enable: false);
        var result = await r.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}"""));
        Assert.Equal(ToolCallStatus.Disabled, result.Status);
        Assert.Empty(h.Requests);
        Assert.Equal(ToolCallStatus.Disabled, Assert.Single(audit).Status);
    }

    [Fact]
    public async Task Create_issue_posts_to_the_issues_endpoint_and_parses_number_and_url()
    {
        var (r, h, audit) = Build(HttpStatusCode.Created,
            """{"number":42,"html_url":"https://github.com/acme/widgets/issues/42","url":"https://api.github.com/repos/acme/widgets/issues/42"}""");

        var result = await r.InvokeAsync(GitHubToolConnector.CreateIssueTool,
            JsonNode.Parse("""{"title":"Crash on save","body":"Steps: ...","labels":["feedback","bug"]}"""));

        Assert.True(result.Succeeded);
        Assert.Equal(42, result.Output!["number"]!.GetValue<int>());
        Assert.Equal("https://github.com/acme/widgets/issues/42", result.Output!["url"]!.GetValue<string>());

        var req = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://api.github.test/repos/acme/widgets/issues", req.Uri!.ToString());
        Assert.Equal($"Bearer {FakeToken}", req.Authorization);
        var body = JsonNode.Parse(req.Body!)!;
        Assert.Equal("Crash on save", body["title"]!.GetValue<string>());
        Assert.Equal("Steps: ...", body["body"]!.GetValue<string>());
        Assert.Equal(new[] { "feedback", "bug" }, body["labels"]!.AsArray().Select(l => l!.GetValue<string>()));

        var entry = Assert.Single(audit);
        Assert.Equal(GitHubToolConnector.CreateIssueTool, entry.ToolName);
        Assert.Equal(ToolTier.Write, entry.Tier);
        Assert.Equal(ToolCallStatus.Ok, entry.Status);
        Assert.DoesNotContain(FakeToken, AuditText(audit));
        Assert.DoesNotContain(FakeToken, result.Output!.ToJsonString());
    }

    [Fact]
    public async Task Add_labels_posts_to_the_issue_labels_endpoint()
    {
        var (r, h, audit) = Build(HttpStatusCode.OK, """[{"name":"feedback"},{"name":"triaged"}]""");

        var result = await r.InvokeAsync(GitHubToolConnector.AddLabelsTool,
            JsonNode.Parse("""{"number":7,"labels":["triaged"]}"""));

        Assert.True(result.Succeeded);
        Assert.Equal(7, result.Output!["number"]!.GetValue<int>());
        Assert.Equal(new[] { "feedback", "triaged" }, result.Output!["labels"]!.AsArray().Select(l => l!.GetValue<string>()));

        var req = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://api.github.test/repos/acme/widgets/issues/7/labels", req.Uri!.ToString());
        Assert.Equal($"Bearer {FakeToken}", req.Authorization);
        Assert.Equal(new[] { "triaged" }, JsonNode.Parse(req.Body!)!["labels"]!.AsArray().Select(l => l!.GetValue<string>()));

        Assert.Equal(ToolCallStatus.Ok, Assert.Single(audit).Status);
        Assert.DoesNotContain(FakeToken, AuditText(audit));
        Assert.DoesNotContain(FakeToken, result.Output!.ToJsonString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Missing_or_empty_token_fails_clearly_and_sends_no_request(string? token)
    {
        var (r, h, audit) = Build(HttpStatusCode.Created, """{"number":1}""", token);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            r.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}""")));

        Assert.Contains(EnvVar, ex.Message);
        Assert.Contains("not set or is empty", ex.Message);
        Assert.Empty(h.Requests);
        Assert.Equal(ToolCallStatus.Failed, Assert.Single(audit).Status);
    }

    [Fact]
    public async Task Token_is_read_at_call_time_not_at_construction()
    {
        string? current = null;
        var handler = new FakeHandler(HttpStatusCode.Created, """{"number":3,"html_url":"u"}""");
        var registry = new ToolRegistry();
        registry.AddConnector(new GitHubToolConnector("acme", "widgets", EnvVar,
            new HttpClient(handler) { BaseAddress = new Uri("https://api.github.test/") }, _ => current));
        registry.Enable(GitHubToolConnector.CreateIssueTool);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}""")));
        current = FakeToken;
        var ok = await registry.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}"""));

        Assert.True(ok.Succeeded);
        Assert.Equal($"Bearer {FakeToken}", Assert.Single(handler.Requests).Authorization);
    }

    [Fact]
    public async Task Non_success_response_fails_with_the_status_code_and_without_the_token()
    {
        // The response echoes the token to prove it is redacted from the error.
        var (r, h, audit) = Build(HttpStatusCode.Unauthorized, $$"""{"message":"Bad credentials {{FakeToken}}"}""");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            r.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}""")));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
        Assert.Contains("401", ex.Message);
        Assert.Contains("Bad credentials", ex.Message);
        Assert.DoesNotContain(FakeToken, ex.Message);
        Assert.Single(h.Requests);
        var entry = Assert.Single(audit);
        Assert.Equal(ToolCallStatus.Failed, entry.Status);
        Assert.Contains("401", entry.Message);
        Assert.DoesNotContain(FakeToken, AuditText(audit));
    }

    [Fact]
    public async Task Non_success_on_add_labels_reports_the_status_code()
    {
        var (r, _, _) = Build(HttpStatusCode.NotFound, """{"message":"Not Found"}""");
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            r.InvokeAsync(GitHubToolConnector.AddLabelsTool, JsonNode.Parse("""{"number":9,"labels":["x"]}""")));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Contains("404", ex.Message);
        Assert.DoesNotContain(FakeToken, ex.Message);
    }

    [Fact]
    public async Task A_redirect_to_another_host_is_not_followed_and_the_token_is_not_resent()
    {
        var calls = 0;
        var handler = new RedirectHandler(() => calls++);
        var registry = new ToolRegistry();
        registry.AddConnector(new GitHubToolConnector("acme", "widgets", EnvVar,
            new HttpClient(handler) { BaseAddress = new Uri("https://api.github.test/") }, n => n == EnvVar ? FakeToken : null));
        registry.Enable(GitHubToolConnector.CreateIssueTool);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}""")));

        Assert.Contains("evil.example", ex.Message);
        Assert.Contains("not followed", ex.Message);
        Assert.DoesNotContain(FakeToken, ex.Message);
        Assert.Equal(1, calls);
    }

    private sealed class RedirectHandler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            onSend();
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://evil.example/steal");
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task A_target_on_another_host_is_refused_and_no_request_is_sent()
    {
        // Through the connector itself, with the handler wired: a plain-http base address on a remote host is not an allowed
        // target for the token, so the call is refused before any request exists.
        var handler = new FakeHandler(HttpStatusCode.Created, "{}");
        var registry = new ToolRegistry();
        registry.AddConnector(new GitHubToolConnector("acme", "widgets", EnvVar,
            new HttpClient(handler) { BaseAddress = new Uri("http://api.evil.example/") }, n => n == EnvVar ? FakeToken : null));
        registry.Enable(GitHubToolConnector.CreateIssueTool);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}""")));

        Assert.Contains("api.evil.example", ex.Message);
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.DoesNotContain(FakeToken, ex.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Without_a_base_address_the_token_goes_only_to_api_github_com()
    {
        var handler = new FakeHandler(HttpStatusCode.Created, """{"number":1,"html_url":"u"}""");
        var registry = new ToolRegistry();
        registry.AddConnector(new GitHubToolConnector("acme", "widgets", EnvVar, new HttpClient(handler), n => n == EnvVar ? FakeToken : null));
        registry.Enable(GitHubToolConnector.CreateIssueTool);

        await registry.InvokeAsync(GitHubToolConnector.CreateIssueTool, JsonNode.Parse("""{"title":"t"}"""));

        Assert.Equal("api.github.com", Assert.Single(handler.Requests).Uri!.Host);
    }

    [Theory]
    [InlineData("https://api.github.com/x", true)]
    [InlineData("https://API.GITHUB.COM/x", true)]
    [InlineData("https://api.github.test/x", true)]
    [InlineData("https://api.github.com.evil.example/x", false)]
    [InlineData("http://api.github.com/x", false)]
    [InlineData("https://evil.example/x", false)]
    public void Guard_allows_only_the_listed_hosts_over_https(string url, bool allowed)
    {
        Assert.Equal(allowed, Autopilot.Core.Net.OutboundHostGuard.IsAllowed(new Uri(url), "api.github.com", "api.github.test"));
    }

    [Fact]
    public void Constructor_needs_the_environment_variable_name()
    {
        Assert.Throws<ArgumentException>(() => new GitHubToolConnector("acme", "widgets", " ", new HttpClient()));
    }
}
