using Autopilot.Core.Feedback;
using Xunit;

namespace Autopilot.Core.Tests.Feedback;

public sealed class FeedbackServiceTests : IDisposable
{
    private const string Token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "fb-core-" + Guid.NewGuid().ToString("N"));
    private readonly FakeFeedbackAdapter _adapter = new();

    private FeedbackStore Store => new(_folder);

    private FeedbackService Service => new(Store, _adapter);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private FeedbackReport Preview(string body = "details", string title = "T", int? task = null, string? external = null) =>
        Service.Preview("bug", title, body, task, external, null, DateTimeOffset.UtcNow);

    private void Edit(string id, string from, string to)
    {
        var path = Path.Combine(_folder, id + ".json");
        File.WriteAllText(path, File.ReadAllText(path).Replace(from, to));
    }

    [Fact]
    public void Preview_sends_nothing_and_stores_the_report()
    {
        var report = Preview();

        Assert.Empty(_adapter.Calls);
        Assert.Equal(FeedbackStatus.Previewed, report.Status);
        Assert.Equal(report.Text, Store.Get(report.Id)!.Text);
    }

    [Fact]
    public async Task Confirm_sends_the_exact_previewed_text_and_the_token_env_name()
    {
        var report = Preview("details", "My title", 7, "github:12");

        var sent = await Service.ConfirmAsync(report.Id, "MY_TOKEN_VAR", CancellationToken.None);

        var call = Assert.Single(_adapter.Calls);
        Assert.Equal(report.Text, call.Text);
        Assert.Equal("bug", call.Kind);
        Assert.Equal("My title", call.Title);
        Assert.Equal(7, call.Task);
        Assert.Equal("github:12", call.External);
        Assert.Equal("MY_TOKEN_VAR", call.TokenEnv);
        Assert.Equal(FeedbackStatus.Sent, sent.Status);
        Assert.Equal("FAKE-1", Store.Get(report.Id)!.Created!.Id);
    }

    [Fact]
    public async Task An_edit_after_the_preview_needs_a_new_preview()
    {
        var report = Preview();
        Edit(report.Id, "details", "changed after preview");

        var ex = await Assert.ThrowsAsync<FeedbackException>(() => Service.ConfirmAsync(report.Id, null, CancellationToken.None));

        Assert.Contains("edited after the preview", ex.Message);
        Assert.Empty(_adapter.Calls);
    }

    [Theory]
    [InlineData("\"title\": \"T\"", "\"title\": \"Other\"")]
    [InlineData("\"kind\": \"bug\"", "\"kind\": \"idea\"")]
    [InlineData("\"task\": 7", "\"task\": 8")]
    [InlineData("github:12", "github:13")]
    public async Task A_changed_title_kind_task_or_external_fails_confirm(string from, string to)
    {
        var report = Preview("details", "T", 7, "github:12");
        Edit(report.Id, from, to);

        var ex = await Assert.ThrowsAsync<FeedbackException>(() => Service.ConfirmAsync(report.Id, null, CancellationToken.None));

        Assert.Contains("edited after the preview", ex.Message);
        Assert.Empty(_adapter.Calls);
    }

    [Fact]
    public void Secrets_in_title_body_and_attachment_are_redacted()
    {
        var report = Service.Preview("bug", "title " + Token, "body " + Token, null, null,
            [new FeedbackComposer.Attachment("a.log", "log " + Token)], DateTimeOffset.UtcNow);

        Assert.DoesNotContain(Token, report.Text);
        Assert.DoesNotContain(Token, report.Title);
        Assert.DoesNotContain(Token, File.ReadAllText(Path.Combine(_folder, report.Id + ".json")));
    }

    [Fact]
    public void Add_refuses_a_report_over_the_size_cap()
    {
        var ex = Assert.Throws<FeedbackException>(() => Preview(new string('x', FeedbackComposer.MaxTextChars + 1)));

        Assert.Contains("limit", ex.Message);
        Assert.Empty(Store.List());
    }

    [Fact]
    public async Task Confirm_refuses_a_report_over_the_size_cap_even_with_a_matching_hash()
    {
        var big = new string('x', FeedbackComposer.MaxTextChars + 1);
        var report = Preview();
        var forged = report with
        {
            Text = big,
            TextSha256 = FeedbackComposer.Sha256(big),
            PreviewSha256 = FeedbackComposer.PreviewHash(report.Kind, report.Title, report.Task, report.External, big),
        };
        Store.Save(forged);

        var ex = await Assert.ThrowsAsync<FeedbackException>(() => Service.ConfirmAsync(report.Id, null, CancellationToken.None));

        Assert.Contains("limit", ex.Message);
        Assert.Empty(_adapter.Calls);
    }

    [Fact]
    public async Task A_corrupt_report_file_gives_a_feedback_error_not_a_json_exception()
    {
        var report = Preview();
        File.WriteAllText(Path.Combine(_folder, report.Id + ".json"), "{ not json");

        var ex = await Assert.ThrowsAsync<FeedbackException>(() => Service.ConfirmAsync(report.Id, null, CancellationToken.None));

        Assert.Contains("corrupt", ex.Message);
        Assert.Empty(_adapter.Calls);
    }

    [Fact]
    public async Task A_sent_report_cannot_be_sent_again()
    {
        var report = Preview();
        await Service.ConfirmAsync(report.Id, null, CancellationToken.None);

        await Assert.ThrowsAsync<FeedbackException>(() => Service.ConfirmAsync(report.Id, null, CancellationToken.None));

        Assert.Single(_adapter.Calls);
    }
}
