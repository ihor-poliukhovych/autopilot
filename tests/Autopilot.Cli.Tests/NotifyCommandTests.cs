using System.Net;
using Autopilot.Core.Config;
using Autopilot.Core.Notifications;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>notify test</c> over a fake HTTP handler. No network.</summary>
public sealed class NotifyCommandTests : IDisposable
{
    private const string Secret = "s3cr3t-value-for-test";

    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private sealed class FakeHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<(string Url, string Body, string? Signature)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            request.Headers.TryGetValues(WebhookNotifier.SignatureHeader, out var sig);
            Calls.Add((request.RequestUri!.ToString(), body, sig?.FirstOrDefault()));
            return new HttpResponseMessage(status);
        }
    }

    private async Task<TestRepo> SetUpAsync(WebhookConfig? webhook, bool storeSecret)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.cs"] = "class A {}" });
        var output = new StringWriter();
        var add = await CliApp.RunAsync(["project", "add", "shop", "--repo", repo.Root, "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false });
        Assert.Equal(0, add);
        if (webhook is not null)
        {
            ConfigLoader.Save(new AutopilotConfig { Notifications = new NotificationsConfig { Webhook = webhook } }, repo.Root, Path.Combine(WorkspacePath, "projects", "shop"));
        }

        if (storeSecret)
        {
            new WorkspaceSettings(Workspace.Resolve(WorkspacePath, notice: _ => { })).Set(WorkspaceSettings.WebhookSecretName("shop"), Secret);
        }

        return repo;
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(FakeHandler handler)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false, WebhookHandler = handler };
        var exit = await CliApp.RunAsync(["notify", "test", "--project", "shop", "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Sends_one_signed_sample_and_prints_the_result_without_the_secret()
    {
        using var repo = await SetUpAsync(new WebhookConfig { Url = "https://hooks.example.com/in?channel=ops", Events = ["failed"] }, storeSecret: true);
        var handler = new FakeHandler(HttpStatusCode.OK);

        var (exit, output, error) = await RunAsync(handler);

        Assert.Equal(0, exit);
        var call = Assert.Single(handler.Calls);
        Assert.Equal("https://hooks.example.com/in?channel=ops", call.Url);
        Assert.Contains("\"state\":\"done\"", call.Body);
        Assert.Equal(WebhookNotifier.Sign(call.Body, Secret), call.Signature);
        Assert.Contains("HTTP 200", output);
        Assert.Contains("signed", output);
        Assert.Contains("https://hooks.example.com", output);
        Assert.DoesNotContain("channel=ops", output);
        Assert.DoesNotContain(Secret, output + error);
        Assert.DoesNotContain(call.Signature!, output + error);
    }

    [Fact]
    public async Task A_rejecting_endpoint_fails_the_command_and_names_the_status()
    {
        using var repo = await SetUpAsync(new WebhookConfig { Url = "https://hooks.example.com/in" }, storeSecret: true);
        var handler = new FakeHandler(HttpStatusCode.BadRequest);

        var (exit, output, error) = await RunAsync(handler);

        Assert.Equal(1, exit);
        Assert.Contains("HTTP 400", error);
        Assert.DoesNotContain(Secret, output + error);
    }

    [Fact]
    public async Task Without_a_url_nothing_is_sent()
    {
        using var repo = await SetUpAsync(null, storeSecret: false);
        var handler = new FakeHandler(HttpStatusCode.OK);

        var (exit, _, error) = await RunAsync(handler);

        Assert.Equal(1, exit);
        Assert.Empty(handler.Calls);
        Assert.Contains("No webhook is configured", error);
    }
}
