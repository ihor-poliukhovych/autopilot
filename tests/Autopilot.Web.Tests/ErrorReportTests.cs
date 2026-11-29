using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Autopilot.Core.Redaction;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Autopilot.Web.Tests;

/// <summary>Error-report mode of the feedback form: redacted preview, explicit confirm, hand-off to IErrorReportSink.</summary>
public sealed class ErrorReportTests
{
    private const string Token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
    private const string Mail = "jane.doe@example.org";
    private const string LocalPath = @"C:\Users\jane\repo\src\Pool.cs";
    private static readonly string Input = $"Crash in {LocalPath} line 3, pushed with {Token}, mail {Mail}";

    private sealed class FakeSink : IErrorReportSink
    {
        public List<string> Received { get; } = [];

        public Task SubmitAsync(string confirmedText, CancellationToken cancellationToken = default)
        {
            Received.Add(confirmedText);
            return Task.CompletedTask;
        }
    }

    /// <summary>A host over the fixture's options with the fake sink registered before the default.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public Host(UiFixture ui, IErrorReportSink sink)
        {
            _app = WebUi.Build(ui.Options, b =>
            {
                b.WebHost.UseTestServer();
                b.Services.AddSingleton(sink);
            });
            _app.StartAsync().GetAwaiter().GetResult();
            Client = _app.GetTestServer().CreateClient();
        }

        public HttpClient Client { get; }

        public async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Add(SessionGuard.RequestHeader, "1");
            request.Headers.Add("Origin", "http://localhost");
            request.Content = JsonContent.Create(body);
            using var response = await Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_preview_endpoint_replaces_a_token_an_email_and_a_local_path()
    {
        await using var ui = new UiFixture();
        var (status, body) = await ui.PostAsync("/api/feedback/error-report/preview", new { details = Input });

        Assert.Equal(HttpStatusCode.OK, status);
        var text = body.GetProperty("text").GetString()!;
        Assert.Equal(SecretRedactor.Redact(Input).Trim(), text);
        Assert.Contains(SecretRedactor.Token, text);
        Assert.Contains(SecretRedactor.Email, text);
        Assert.Contains(SecretRedactor.Path, text);
        Assert.DoesNotContain(Token, text);
        Assert.DoesNotContain(Mail, text);
        Assert.DoesNotContain("jane", text);
        Assert.Contains("Crash in", text);
    }

    [Fact]
    public async Task The_preview_refuses_empty_details_and_hands_nothing_on()
    {
        await using var ui = new UiFixture();
        var sink = new FakeSink();
        await using var host = new Host(ui, sink);

        var (bad, _) = await host.PostAsync("/api/feedback/error-report/preview", new { details = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        var (ok, _) = await host.PostAsync("/api/feedback/error-report/preview", new { details = Input });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Empty(sink.Received);
    }

    [Fact]
    public async Task Confirm_hands_the_exact_redacted_confirmed_text_to_the_sink()
    {
        await using var ui = new UiFixture();
        var sink = new FakeSink();
        await using var host = new Host(ui, sink);

        var (_, preview) = await host.PostAsync("/api/feedback/error-report/preview", new { details = Input });
        // The person edits the preview and, while editing, types a new secret; the confirm redacts it again.
        var edited = preview.GetProperty("text").GetString() + "\nAlso seen by bob@example.com in /home/bob/app.log";
        var (status, body) = await host.PostAsync("/api/feedback/error-report/confirm", new { text = edited, confirmed = true });

        Assert.Equal(HttpStatusCode.OK, status);
        var expected = SecretRedactor.Redact(edited).Trim();
        Assert.Equal([expected], sink.Received);
        Assert.Equal(expected, body.GetProperty("text").GetString());
        Assert.True(body.GetProperty("handedOn").GetBoolean());
        Assert.DoesNotContain("bob", sink.Received[0]);
        Assert.Contains("Crash in", sink.Received[0]);
    }

    [Fact]
    public async Task Nothing_arrives_without_confirm()
    {
        await using var ui = new UiFixture();
        var sink = new FakeSink();
        await using var host = new Host(ui, sink);

        var (notConfirmed, _) = await host.PostAsync("/api/feedback/error-report/confirm", new { text = "Crash in Pool.cs", confirmed = false });
        var (missing, _) = await host.PostAsync("/api/feedback/error-report/confirm", new { text = "Crash in Pool.cs" });
        var (empty, _) = await host.PostAsync("/api/feedback/error-report/confirm", new { text = " ", confirmed = true });

        Assert.Equal(HttpStatusCode.BadRequest, notConfirmed);
        Assert.Equal(HttpStatusCode.BadRequest, missing);
        Assert.Equal(HttpStatusCode.BadRequest, empty);
        Assert.Empty(sink.Received);
    }

    [Fact]
    public async Task The_do_nothing_sink_is_registered_by_default()
    {
        await using var ui = new UiFixture();
        await using var app = WebUi.Build(ui.Options, b => b.WebHost.UseTestServer());
        Assert.IsType<NoOpErrorReportSink>(app.Services.GetRequiredService<IErrorReportSink>());

        var (status, _) = await ui.PostAsync("/api/feedback/error-report/confirm", new { text = "Crash", confirmed = true });
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public void The_form_has_an_error_report_mode_with_preview_edit_and_confirm()
    {
        var js = WwwrootFiles.Read("js/feedback.js");
        Assert.Contains("['error', 'Error report']", js);
        Assert.Contains("['bug', 'Bug'], ['idea', 'Idea'], ['question', 'Question']", js);
        Assert.Contains("id: 'feedback-error-details'", js);
        Assert.Contains("h('textarea', { id: 'feedback-error-redacted'", js);
        Assert.Contains("'/feedback/error-report/preview'", js);
        Assert.Contains("'/feedback/error-report/confirm', { text: redacted.value, confirmed: true }", js);
        Assert.Contains("'Confirm and hand on'", js);
        // Editing the redacted box after a preview resets to a new preview and confirm.
        Assert.Contains("redacted.addEventListener('input', () => { if (previewed) resetError(); })", js);
        // The GitHub flow is still there.
        Assert.Contains("window.open(prepared.url, '_blank', 'noopener')", js);
    }
}
