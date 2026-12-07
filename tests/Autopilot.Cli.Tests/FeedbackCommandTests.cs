using System.Text.Json;
using Autopilot.Core.Feedback;

namespace Autopilot.Cli.Tests;

/// <summary><c>feedback add | list | show</c>: preview only, redaction, size cap and the JSON shape. No network.</summary>
public sealed class FeedbackCommandTests : IDisposable
{
    private const string Token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
    private const string Password = "hunter2-very-private";

    private readonly TempFolder _temp = new();

    public void Dispose() => _temp.Dispose();

    private sealed class FakeAdapter : IFeedbackAdapter
    {
        public List<FeedbackSendRequest> Calls { get; } = [];

        public Task<FeedbackSendResult> SendAsync(FeedbackSendRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            return Task.FromResult(new FeedbackSendResult(true, "ok"));
        }
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(IFeedbackAdapter? adapter, string? stdin, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(new StringReader(stdin ?? string.Empty), output, error) { FeedbackAdapter = adapter };
        var exit = await CliApp.RunAsync([.. args, "--project", _temp.Path], context);
        return (exit, output.ToString(), error.ToString());
    }

    private string StoredFiles() => string.Concat(
        Directory.EnumerateFiles(Path.Combine(_temp.Path, ".autopilot"), "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    [Fact]
    public async Task Add_prints_the_redacted_text_and_a_preview_id_and_sends_nothing()
    {
        var adapter = new FakeAdapter();
        var body = _temp.Write("body.md", "The build fails.");

        var (exit, output, _) = await RunAsync(adapter, null, "feedback", "add", "--kind", "bug", "--title", "Build fails", "--body-file", body, "--task", "12", "--external", "github:77");

        Assert.Equal(0, exit);
        Assert.Empty(adapter.Calls);
        Assert.Contains("[bug] Build fails", output);
        Assert.Contains("The build fails.", output);
        Assert.Contains("Task: #12", output);
        Assert.Contains("External: github:77", output);
        var id = output.Split('\n').Select(l => l.Trim()).Single(l => l.StartsWith("Preview id: ", StringComparison.Ordinal))["Preview id: ".Length..];
        var stored = new FeedbackStore(Path.Combine(_temp.Path, ".autopilot", "feedback")).Get(id);
        Assert.NotNull(stored);
        Assert.Equal(FeedbackStatus.Previewed, stored.Status);
        Assert.Contains(stored.Text, output);
    }

    [Fact]
    public async Task Add_reads_the_body_from_standard_input()
    {
        var (exit, output, _) = await RunAsync(null, "from stdin", "feedback", "add", "--kind", "idea", "--title", "Idea", "--body-file", "-");

        Assert.Equal(0, exit);
        Assert.Contains("from stdin", output);
    }

    [Fact]
    public async Task Secrets_in_title_body_and_attachments_never_reach_output_or_the_stored_report()
    {
        var body = _temp.Write("body.md", $"token is {Token}\npassword={Password}\n-----BEGIN RSA PRIVATE KEY-----\nMIIEabc123secretkeymaterial\n-----END RSA PRIVATE KEY-----");
        var log = _temp.Write("logs/run.log", $"Authorization: Bearer abcdef0123456789xyz\napi_key={Password}\n");

        var (exit, output, error) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", $"oops {Token}", "--body-file", body, "--attach", log);
        var (_, listJson, _) = await RunAsync(null, null, "feedback", "list", "--json");

        Assert.Equal(0, exit);
        foreach (var text in new[] { output, error, listJson, StoredFiles() })
        {
            Assert.DoesNotContain(Token, text);
            Assert.DoesNotContain(Password, text);
            Assert.DoesNotContain("MIIEabc123secretkeymaterial", text);
            Assert.DoesNotContain("abcdef0123456789xyz", text);
        }

        Assert.Contains("[REDACTED:", output);
        Assert.Contains("run.log", output);
    }

    [Fact]
    public async Task A_private_key_across_the_attachment_cut_point_never_reaches_output_or_the_stored_report()
    {
        var keyLines = string.Concat(Enumerable.Repeat("MIIEcutpointkeymaterial0123456789abcdefghij\n", 200));
        var log = _temp.Write("logs/long.log", $"start\n-----BEGIN RSA PRIVATE KEY-----\n{keyLines}-----END RSA PRIVATE KEY-----\nend of log\n");
        Assert.True(File.ReadAllText(log).Length > FeedbackComposer.MaxAttachmentChars);
        var body = _temp.Write("body.md", "see log");

        var (exit, output, error) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "Long log", "--body-file", body, "--attach", log);

        Assert.Equal(0, exit);
        foreach (var text in new[] { output, error, StoredFiles() })
        {
            Assert.DoesNotContain("MIIEcutpointkeymaterial", text);
        }

        Assert.Contains("[REDACTED:", output);
    }

    [Fact]
    public async Task A_run_folder_attachment_brings_its_log_files_redacted()
    {
        _temp.Write("run/out.log", $"secret={Password}");
        var body = _temp.Write("body.md", "see the run");

        var (exit, output, _) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "Run", "--body-file", body, "--attach", _temp.Combine("run"));

        Assert.Equal(0, exit);
        Assert.Contains("out.log", output);
        Assert.DoesNotContain(Password, output);
    }

    [Fact]
    public async Task A_report_over_the_size_cap_is_refused_with_a_message_and_nothing_is_stored()
    {
        var body = _temp.Write("big.md", new string('a', FeedbackComposer.MaxTextChars + 1));

        var (exit, _, error) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "Big", "--body-file", body);

        Assert.NotEqual(0, exit);
        Assert.Contains("limit is " + FeedbackComposer.MaxTextChars, error);
        Assert.Empty(new FeedbackStore(Path.Combine(_temp.Path, ".autopilot", "feedback")).List());
    }

    [Theory]
    [InlineData("crash", "ok")]
    [InlineData("bug", "   ")]
    public async Task A_bad_kind_or_an_empty_body_fails(string kind, string text)
    {
        var body = _temp.Write("b.md", text);

        var (exit, _, error) = await RunAsync(null, null, "feedback", "add", "--kind", kind, "--title", "T", "--body-file", body);

        Assert.NotEqual(0, exit);
        Assert.NotEmpty(error);
    }

    [Fact]
    public async Task Add_has_no_yes_option()
    {
        var body = _temp.Write("b.md", "x");

        var (exit, _, _) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "T", "--body-file", body, "--yes");

        Assert.NotEqual(0, exit);
    }

    [Fact]
    public async Task Json_shape_of_add_list_and_show_is_stable()
    {
        var body = _temp.Write("b.md", "details");
        var (_, addJson, _) = await RunAsync(null, null, "feedback", "add", "--kind", "question", "--title", "Q", "--body-file", body, "--json");
        var id = JsonDocument.Parse(addJson).RootElement.GetProperty("id").GetString()!;

        var (_, listJson, _) = await RunAsync(null, null, "feedback", "list", "--json");
        var (showExit, showJson, _) = await RunAsync(null, null, "feedback", "show", id, "--json");

        Assert.Equal(0, showExit);
        string[] expected = ["id", "status", "kind", "title", "text", "textSha256", "previewSha256", "task", "external", "createdAt", "adapterResult", "created"];
        var list = JsonDocument.Parse(listJson).RootElement;
        Assert.Equal(JsonValueKind.Array, list.ValueKind);
        var show = JsonDocument.Parse(showJson).RootElement;
        foreach (var item in new[] { list[0], show })
        {
            Assert.Equal(expected.Order(), item.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(id, item.GetProperty("id").GetString());
            Assert.Equal("previewed", item.GetProperty("status").GetString());
            Assert.Equal("question", item.GetProperty("kind").GetString());
            Assert.Equal("[question] Q\n\ndetails".ReplaceLineEndings(), item.GetProperty("text").GetString()!.ReplaceLineEndings());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("adapterResult").ValueKind);
            Assert.Equal(JsonValueKind.Null, item.GetProperty("created").ValueKind);
        }
    }

    private async Task<string> PreviewAsync(string text = "details", string title = "T")
    {
        var body = _temp.Write("p" + Guid.NewGuid().ToString("N") + ".md", text);
        var (_, output, _) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", title, "--body-file", body, "--json");
        return JsonDocument.Parse(output).RootElement.GetProperty("id").GetString()!;
    }

    private FeedbackStore Store() => new(Path.Combine(_temp.Path, ".autopilot", "feedback"));

    [Fact]
    public async Task Confirm_sends_exactly_the_previewed_text_once_and_writes_one_audit_record()
    {
        var adapter = new FakeAdapter();
        var id = await PreviewAsync($"password={Password}");
        var previewed = Store().Get(id)!.Text;

        var before = DateTimeOffset.UtcNow;
        var (exit, output, _) = await RunAsync(adapter, null, "feedback", "confirm", id);

        Assert.Equal(0, exit);
        var call = Assert.Single(adapter.Calls);
        Assert.Equal(previewed, call.Text);
        Assert.DoesNotContain(Password, call.Text);
        Assert.Contains("Sent " + id, output);
        Assert.Equal("sent", Store().Get(id)!.Status);
        Assert.Equal(true, Store().Get(id)!.AdapterResult?.Ok);
        var audit = new FeedbackAudit(Store().Folder).List();
        var entry = Assert.Single(audit);
        Assert.Equal(id, entry.ReportId);
        Assert.Equal(FeedbackComposer.Sha256(previewed), entry.TextSha256);
        Assert.Equal(Store().Get(id)!.Kind, entry.Kind);
        Assert.True(entry.Ok);
        Assert.InRange(entry.At, before, DateTimeOffset.UtcNow);
        Assert.Null(entry.TokenEnv);
        Assert.DoesNotContain(previewed, File.ReadAllText(Path.Combine(Store().Folder, "audit.jsonl")));
        Assert.DoesNotContain(Password, StoredFiles());

        var (again, _, error) = await RunAsync(adapter, null, "feedback", "confirm", id);
        Assert.NotEqual(0, again);
        Assert.Contains("already sent", error);
        Assert.Single(adapter.Calls);
    }

    [Fact]
    public async Task Edited_text_is_rejected_and_needs_a_new_preview()
    {
        var adapter = new FakeAdapter();
        var id = await PreviewAsync();
        var path = Path.Combine(Store().Folder, id + ".json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("details", "changed after preview"));

        var (exit, _, error) = await RunAsync(adapter, null, "feedback", "confirm", id);

        Assert.NotEqual(0, exit);
        Assert.Contains("edited after the preview", error);
        Assert.Empty(adapter.Calls);
        Assert.Empty(new FeedbackAudit(Store().Folder).List());
    }

    [Fact]
    public async Task Confirm_has_no_yes_option()
    {
        var id = await PreviewAsync();

        var (exit, _, _) = await RunAsync(new FakeAdapter(), null, "feedback", "confirm", id, "--yes");

        Assert.NotEqual(0, exit);
    }

    [Fact]
    public async Task Confirm_is_rate_limited()
    {
        var adapter = new FakeAdapter();
        for (var i = 0; i < FeedbackAudit.MaxSendsPerHour; i++)
        {
            var ok = await PreviewAsync("text " + i);
            Assert.Equal(0, (await RunAsync(adapter, null, "feedback", "confirm", ok)).Exit);
        }

        var id = await PreviewAsync("one more");
        var (exit, _, error) = await RunAsync(adapter, null, "feedback", "confirm", id);

        Assert.NotEqual(0, exit);
        Assert.Contains("Rate limit", error);
        Assert.Equal(FeedbackAudit.MaxSendsPerHour, adapter.Calls.Count);
    }

    [Fact]
    public async Task Add_is_rate_limited()
    {
        for (var i = 0; i < FeedbackAudit.MaxPreviewsPerHour; i++)
        {
            await PreviewAsync("text " + i);
        }

        var body = _temp.Write("late.md", "late");
        var (exit, _, error) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "T", "--body-file", body);

        Assert.NotEqual(0, exit);
        Assert.Contains("Rate limit", error);
    }

    [Fact]
    public async Task The_token_variable_is_named_never_printed()
    {
        const string Secret = "tok-value-that-must-not-leak-12345";
        Environment.SetEnvironmentVariable("AUTOPILOT_TEST_FB_TOKEN", Secret);
        try
        {
            var adapter = new FakeAdapter();
            var id = await PreviewAsync();

            var (exit, output, error) = await RunAsync(adapter, null, "feedback", "confirm", id, "--token-env", "AUTOPILOT_TEST_FB_TOKEN");

            Assert.Equal(0, exit);
            foreach (var text in new[] { output, error, StoredFiles() })
            {
                Assert.DoesNotContain(Secret, text);
            }

            Assert.Equal("AUTOPILOT_TEST_FB_TOKEN", Assert.Single(new FeedbackAudit(Store().Folder).List()).TokenEnv);

            var (bad, _, badError) = await RunAsync(adapter, null, "feedback", "confirm", await PreviewAsync("x"), "--token-env", Secret + " value");
            Assert.NotEqual(0, bad);
            Assert.DoesNotContain(Secret, badError);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOPILOT_TEST_FB_TOKEN", null);
        }
    }

    [Fact]
    public async Task Confirm_without_an_adapter_fails_and_a_failed_send_is_stored_and_audited()
    {
        var id = await PreviewAsync();
        var (noAdapter, _, error) = await RunAsync(null, null, "feedback", "confirm", id);
        Assert.NotEqual(0, noAdapter);
        Assert.Contains("No feedback adapter", error);

        var (exit, _, _) = await RunAsync(new FailingAdapter(), null, "feedback", "confirm", id);
        Assert.NotEqual(0, exit);
        Assert.Equal("failed", Store().Get(id)!.Status);
        Assert.False(Assert.Single(new FeedbackAudit(Store().Folder).List()).Ok);
    }

    private sealed class FailingAdapter : IFeedbackAdapter
    {
        public Task<FeedbackSendResult> SendAsync(FeedbackSendRequest request, CancellationToken ct) =>
            Task.FromResult(new FeedbackSendResult(false, "tracker said no"));
    }

    [Fact]
    public async Task A_secret_in_external_is_refused_and_never_reaches_output_list_or_stored_files()
    {
        var body = _temp.Write("body.md", "details");

        var (exit, output, error) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "T", "--body-file", body, "--external", $"github:{Token}");
        var (_, listJson, _) = await RunAsync(null, null, "feedback", "list", "--json");
        var stored = Directory.Exists(Path.Combine(_temp.Path, ".autopilot")) ? StoredFiles() : string.Empty;

        Assert.NotEqual(0, exit);
        foreach (var text in new[] { output, error, listJson, stored })
        {
            Assert.DoesNotContain(Token, text);
        }
    }

    private sealed class SecretCreatedAdapter : IFeedbackAdapter
    {
        public Task<FeedbackSendResult> SendAsync(FeedbackSendRequest request, CancellationToken ct) =>
            Task.FromResult(new FeedbackSendResult(true, "ok", new FeedbackCreated("issue", Token, $"https://x.example/?t={Token}")));
    }

    [Fact]
    public async Task Created_id_and_url_from_the_adapter_are_redacted()
    {
        var id = await PreviewAsync();

        var (exit, output, _) = await RunAsync(new SecretCreatedAdapter(), null, "feedback", "confirm", id);
        var (_, showJson, _) = await RunAsync(null, null, "feedback", "show", id, "--json");

        Assert.Equal(0, exit);
        foreach (var text in new[] { output, showJson, StoredFiles() })
        {
            Assert.DoesNotContain(Token, text);
        }
    }

    [Fact]
    public async Task The_adapter_receives_the_variable_name_not_the_value()
    {
        const string Secret = "tok-value-that-must-not-leak-67890";
        Environment.SetEnvironmentVariable("AUTOPILOT_TEST_FB_TOKEN2", Secret);
        try
        {
            var adapter = new FakeAdapter();
            var id = await PreviewAsync();

            var (exit, _, _) = await RunAsync(adapter, null, "feedback", "confirm", id, "--token-env", "AUTOPILOT_TEST_FB_TOKEN2");

            Assert.Equal(0, exit);
            var call = Assert.Single(adapter.Calls);
            Assert.Equal("AUTOPILOT_TEST_FB_TOKEN2", call.TokenEnv);
            Assert.DoesNotContain(Secret, System.Text.Json.JsonSerializer.Serialize(call));
        }
        finally
        {
            Environment.SetEnvironmentVariable("AUTOPILOT_TEST_FB_TOKEN2", null);
        }
    }

    [Fact]
    public async Task Add_accepts_token_env_and_rejects_a_value_in_its_place()
    {
        var body = _temp.Write("b.md", "x");

        var (ok, _, _) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "T", "--body-file", body, "--token-env", "SOME_TOKEN");
        var (bad, _, error) = await RunAsync(null, null, "feedback", "add", "--kind", "bug", "--title", "T", "--body-file", body, "--token-env", "tok-" + Token + " x");

        Assert.Equal(0, ok);
        Assert.NotEqual(0, bad);
        Assert.DoesNotContain(Token, error);
    }

    [Fact]
    public async Task An_edited_title_after_the_preview_makes_confirm_fail()
    {
        var adapter = new FakeAdapter();
        var id = await PreviewAsync(title: "Original title");
        var path = Path.Combine(Store().Folder, id + ".json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"title\": \"Original title\"", "\"title\": \"Changed title\""));
        Assert.Contains("Changed title", File.ReadAllText(path));

        var (exit, _, error) = await RunAsync(adapter, null, "feedback", "confirm", id);

        Assert.NotEqual(0, exit);
        Assert.Contains("edited after the preview", error);
        Assert.Empty(adapter.Calls);
    }

    [Fact]
    public async Task Confirm_refuses_a_stored_report_over_the_size_cap()
    {
        var adapter = new FakeAdapter();
        var text = new string('a', FeedbackComposer.MaxTextChars + 1);
        var report = Store().Save(new FeedbackReport
        {
            Id = "fb-0123456789",
            Status = FeedbackStatus.Previewed,
            Kind = "bug",
            Title = "Big",
            Text = text,
            TextSha256 = FeedbackComposer.Sha256(text),
            PreviewSha256 = FeedbackComposer.PreviewHash("bug", "Big", null, null, text),
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var (exit, _, error) = await RunAsync(adapter, null, "feedback", "confirm", report.Id);

        Assert.Equal(1, exit);
        Assert.Contains("limit is " + FeedbackComposer.MaxTextChars, error);
        Assert.Empty(adapter.Calls);
    }

    [Fact]
    public async Task A_corrupt_stored_report_gives_a_clear_error_and_exit_code_1()
    {
        var adapter = new FakeAdapter();
        Directory.CreateDirectory(Store().Folder);
        File.WriteAllText(Path.Combine(Store().Folder, "fb-abcdef0123.json"), "{ not json");

        var (exit, _, error) = await RunAsync(adapter, null, "feedback", "confirm", "fb-abcdef0123");

        Assert.Equal(1, exit);
        Assert.Contains("corrupt", error);
        Assert.Empty(adapter.Calls);
    }

    [Fact]
    public async Task Show_of_an_unknown_id_fails()
    {
        var (exit, _, error) = await RunAsync(null, null, "feedback", "show", "fb-0000000000");

        Assert.NotEqual(0, exit);
        Assert.Contains("There is no report", error);
    }
}
