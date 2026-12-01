using System.Net;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Settings;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>The notifications group of the project settings: url, events and the secret variable name are saved; the secret is never echoed.</summary>
public sealed class NotificationSettingsTests
{
    private const string Url = "/api/projects/demo/notifications";
    private const string Secret = "s3cr3t-value-123";

    [Fact]
    public async Task Default_view_is_off_with_all_events_and_no_secret()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.GetAsync(Url);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("url").ValueKind);
        Assert.Equal(4, view.GetProperty("events").GetArrayLength());
        Assert.False(view.GetProperty("secretSet").GetBoolean());
    }

    [Fact]
    public async Task The_page_saves_url_events_and_variable_name_and_hides_the_secret()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, view) = await ui.SendAsync(HttpMethod.Put, Url,
            new { url = "https://example.com/hook", events = new[] { "done", "failed" }, secretEnvVar = "MY_HOOK_SECRET", secret = Secret });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("https://example.com/hook", view.GetProperty("url").GetString());
        Assert.Equal("done,failed", string.Join(",", view.GetProperty("events").EnumerateArray().Select(e => e.GetString())));
        Assert.Equal("MY_HOOK_SECRET", view.GetProperty("secretEnvVar").GetString());
        Assert.True(view.GetProperty("secretSet").GetBoolean());
        Assert.DoesNotContain(Secret, view.GetRawText());

        var (_, again) = await ui.GetAsync(Url);
        Assert.DoesNotContain(Secret, again.GetRawText());
        Assert.Equal("https://example.com/hook", again.GetProperty("url").GetString());

        // autopilot.json holds the url, the events and the name, never the value.
        var project = new ProjectRegistry(ui.Workspace).Get("demo")!;
        var file = File.ReadAllText(new ProjectSettingsService(project.RepositoryFolder, ui.Workspace.ProjectFolder("demo")).Path);
        Assert.Contains("MY_HOOK_SECRET", file);
        Assert.DoesNotContain(Secret, file);
        Assert.Equal(Secret, new WorkspaceSettings(ui.Workspace).Get(WorkspaceSettings.WebhookSecretName("demo")));

        var (_, settingsPage) = await ui.GetAsync("/api/projects/demo/setup");
        Assert.DoesNotContain(Secret, settingsPage.GetRawText());
    }

    [Fact]
    public async Task An_empty_secret_removes_it_and_a_missing_one_keeps_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.SendAsync(HttpMethod.Put, Url, new { url = "https://example.com/hook", secret = Secret });

        var (_, kept) = await ui.SendAsync(HttpMethod.Put, Url, new { url = "https://example.com/other" });
        Assert.True(kept.GetProperty("secretSet").GetBoolean());

        var (_, removed) = await ui.SendAsync(HttpMethod.Put, Url, new { secret = "" });
        Assert.False(removed.GetProperty("secretSet").GetBoolean());
    }

    [Fact]
    public async Task A_bad_url_or_event_is_refused_and_nothing_is_saved()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (badUrl, _) = await ui.SendAsync(HttpMethod.Put, Url, new { url = "not a url" });
        var (badEvent, _) = await ui.SendAsync(HttpMethod.Put, Url, new { events = new[] { "bogus" } });

        Assert.Equal(HttpStatusCode.BadRequest, badUrl);
        Assert.Equal(HttpStatusCode.BadRequest, badEvent);
        var (_, view) = await ui.GetAsync(Url);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("url").ValueKind);
    }

    [Fact]
    public async Task The_settings_page_has_a_notifications_group_with_a_write_only_secret_field()
    {
        var root = AppContext.BaseDirectory;
        var js = Directory.EnumerateFiles(root, "notifypanel.js", SearchOption.AllDirectories).FirstOrDefault()
            ?? Directory.EnumerateFiles(Path.GetFullPath(Path.Combine(root, "../../../../../src/Autopilot.Web/wwwroot/js")), "notifypanel.js").Single();
        var text = await File.ReadAllTextAsync(js);

        Assert.Contains("type: 'password'", text);
        Assert.Contains("value: ''", text);
        Assert.DoesNotContain("view.secret ", text);
    }
}
