using System.Net;
using System.Text.Json;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>The sign-ins of Settings: the list with state and last use, Add a sign-in, check and remove (task 850, ADR 0074 part 4).</summary>
public sealed class SignInSettingsTests
{
    private const string List = "/api/claude/sign-ins";

    private static JsonElement Row(JsonElement list, string name) => list.EnumerateArray().Single(r => r.GetProperty("name").GetString() == name);

    private static string Folder(UiFixture ui, string name) => Path.Combine(ui.Workspace.Root, ClaudeSignInFolders.RootName, name);

    [Fact]
    public async Task With_no_sign_in_added_the_list_has_the_default_one_that_cannot_be_removed()
    {
        await using var ui = new UiFixture();

        var (status, list) = await ui.GetAsync(List);
        var (removeStatus, _) = await ui.SendAsync(HttpMethod.Delete, List + "/default");

        Assert.Equal(HttpStatusCode.OK, status);
        var row = Assert.Single(list.EnumerateArray());
        Assert.Equal("default", row.GetProperty("name").GetString());
        Assert.True(row.GetProperty("isDefault").GetBoolean());
        Assert.Equal("ready", row.GetProperty("state").GetString());
        Assert.False(row.GetProperty("canRemove").GetBoolean());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("lastUse").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, removeStatus);
    }

    [Fact]
    public async Task Adding_a_sign_in_does_not_sign_out_any_existing_one()
    {
        await using var ui = new UiFixture();
        var rotation = new ClaudeSignInRotation(ui.Workspace);
        var existing = Path.Combine(ui.Workspace.Root, "my-work-folder");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, ".credentials.json"), "login");
        new ClaudeSignIns(new WorkspaceSettings(ui.Workspace)).Add("work", existing);

        var (status, added) = await ui.PostAsync(List);
        var (_, list) = await ui.GetAsync(List);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("account-1", added.GetProperty("signIn").GetProperty("name").GetString());
        Assert.True(added.GetProperty("login").GetProperty("started").GetBoolean());
        // The existing sign-in is still ready and its folder and login are untouched.
        Assert.Equal("ready", Row(list, "work").GetProperty("state").GetString());
        Assert.Equal("login", File.ReadAllText(Path.Combine(existing, ".credentials.json")));
        Assert.DoesNotContain("work", rotation.Out().Keys);
        // The login opened in the new folder only, never in the folder of this process.
        Assert.Equal([Folder(ui, "account-1")], ui.ClaudeAccount.LoginFolders.Select(f => f!));
        Assert.True(Directory.Exists(Folder(ui, "account-1")));
        // Until it is signed in, the new sign-in is out of the rotation, so no run goes to it.
        Assert.Equal("signed-out", Row(list, "account-1").GetProperty("state").GetString());
        Assert.All(Enumerable.Range(0, 4), _ => Assert.Equal("work", rotation.Next().Name));
    }

    [Fact]
    public async Task Adding_the_first_sign_in_keeps_the_login_of_this_computer_in_use()
    {
        await using var ui = new UiFixture();

        await ui.PostAsync(List);
        var (_, list) = await ui.GetAsync(List);

        Assert.Equal(["default", "account-1"], list.EnumerateArray().Select(r => r.GetProperty("name").GetString()!));
        Assert.Equal("ready", Row(list, "default").GetProperty("state").GetString());
        Assert.False(Row(list, "default").GetProperty("canRemove").GetBoolean());
        Assert.True(Row(list, "account-1").GetProperty("canRemove").GetBoolean());
        Assert.True(Row(list, "account-1").GetProperty("deletesFolder").GetBoolean());
        Assert.Equal("default", new ClaudeSignInRotation(ui.Workspace).Next().Name);
    }

    [Fact]
    public async Task A_name_can_be_given_and_a_bad_or_taken_one_is_refused_without_a_folder()
    {
        await using var ui = new UiFixture();

        var (ok, added) = await ui.PostAsync(List, new { name = "second-sub" });
        var (taken, _) = await ui.PostAsync(List, new { name = "second-sub" });
        var (bad, _) = await ui.PostAsync(List, new { name = "../escape" });

        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal("second-sub", added.GetProperty("signIn").GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, taken);
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Equal(["second-sub"], Directory.GetDirectories(Path.Combine(ui.Workspace.Root, ClaudeSignInFolders.RootName)).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_sign_in_whose_plan_ended_is_named_in_the_list_and_the_inbox_until_a_check_works()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = Path.Combine(ui.Workspace.Root, "second");
        new ClaudeSignIns(new WorkspaceSettings(ui.Workspace)).AddKeepingDefault("second", folder);
        ui.ClaudeAccount.FolderStatus[folder] = new ClaudeAccountView(false, null, null, null, "said so") { PlanEnded = true };

        var (_, failed) = await ui.PostAsync(List + "/second/check");
        new Autopilot.Core.Pool.PoolStateStore(ui.Workspace, "demo").Resume();
        var (_, list) = await ui.GetAsync(List);
        var (_, inbox) = await ui.GetAsync("/api/projects/demo/inbox");
        ui.ClaudeAccount.FolderStatus.Remove(folder);
        var (_, paid) = await ui.PostAsync(List + "/second/check");
        var (_, after) = await ui.GetAsync("/api/projects/demo/inbox");

        Assert.Equal("plan-ended", failed.GetProperty("signIn").GetProperty("state").GetString());
        Assert.Equal("plan-ended", Row(list, "second").GetProperty("state").GetString());
        Assert.Equal("ready", Row(list, "default").GetProperty("state").GetString());
        var item = Assert.Single(inbox.EnumerateArray(), i => i.GetProperty("kind").GetString() == "sign-in");
        Assert.Equal("The plan of the Claude Code sign-in \"second\" ended or a payment is due", item.GetProperty("title").GetString());
        Assert.Contains("Pay or renew", item.GetProperty("parkReason").GetString(), StringComparison.Ordinal);
        Assert.Equal("ready", paid.GetProperty("signIn").GetProperty("state").GetString());
        Assert.DoesNotContain(after.EnumerateArray(), i => i.GetProperty("kind").GetString() == "sign-in");
    }

    [Fact]
    public async Task The_inbox_offers_to_remove_an_added_sign_in_with_an_ended_plan_and_never_the_default_one()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new ClaudeSignIns(new WorkspaceSettings(ui.Workspace)).AddKeepingDefault("second", Path.Combine(ui.Workspace.Root, "second"));
        var rotation = new ClaudeSignInRotation(ui.Workspace);
        rotation.MarkPlanEnded("default");
        rotation.MarkPlanEnded("second");

        var (_, inbox) = await ui.GetAsync("/api/projects/demo/inbox");

        var texts = inbox.EnumerateArray().Where(i => i.GetProperty("kind").GetString() == "sign-in").ToDictionary(i => i.GetProperty("id").GetString()!, i => i.GetProperty("parkReason").GetString()!);
        Assert.EndsWith("autopilot sign-in remove second.", texts["second"], StringComparison.Ordinal);
        Assert.DoesNotContain("sign-in remove", texts["default"], StringComparison.Ordinal);
    }

    [Fact]
    public void The_inbox_title_of_an_ended_plan_pause_says_why_and_promises_a_try_only_when_one_is_scheduled()
    {
        var now = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        var pause = new Autopilot.Core.Pool.PoolPause(Autopilot.Core.Evals.PlanEnded.Reason, now.AddMinutes(30), now);

        Assert.Equal("No Claude Code sign-in can be used: a plan ended or a payment is due. The pool is paused.", TaskOperations.PausedTitle(pause, TimeZoneInfo.Utc));
        Assert.Equal("No Claude Code sign-in can be used: a plan ended or a payment is due. The pool is paused and tries again by itself at 12:30.",
            TaskOperations.PausedTitle(pause with { RestartScheduled = true }, TimeZoneInfo.Utc));
    }

    [Fact]
    public async Task A_sign_in_at_its_limit_shows_its_reset_time_and_the_last_use_is_shown()
    {
        await using var ui = new UiFixture();
        var folder = Path.Combine(ui.Workspace.Root, "limited");
        new ClaudeSignIns(new WorkspaceSettings(ui.Workspace)).Add("limited", folder);
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        new ClaudeSignInRotation(ui.Workspace).MarkLimited("limited", reset, "Claude usage limit reached");
        var store = new Autopilot.Core.Runs.AgentRunStore(ui.Workspace, "demo");
        var used = DateTimeOffset.UtcNow.AddMinutes(-7);
        var id = store.Start("1", Autopilot.Core.Runs.AgentRunRoles.Builder, null, null, null, used);
        store.Finish(id, used.AddMinutes(1), true, Autopilot.Core.TokenUsage.Zero, null, null, null, signIn: "limited");

        var (_, list) = await ui.GetAsync(List);

        var row = Row(list, "limited");
        Assert.Equal("limit", row.GetProperty("state").GetString());
        Assert.Equal(reset.ToUnixTimeSeconds(), row.GetProperty("until").GetDateTimeOffset().ToUnixTimeSeconds());
        Assert.Equal(used.ToUnixTimeSeconds(), row.GetProperty("lastUse").GetDateTimeOffset().ToUnixTimeSeconds());
    }

    private static void SeedUsage(UiFixture ui, string name, double week, DateTimeOffset readAt)
    {
        using var connection = ui.Workspace.Open();
        Db.Execute(connection,
            "INSERT INTO claude_sign_in_usage (name, session_percent, session_resets_at, week_percent, week_resets_at, read_at, checked_at) VALUES ($n, 19, $s, $w, $r, $a, $a)",
            ("$n", name), ("$s", Db.Stamp(readAt.AddHours(1))), ("$w", week), ("$r", Db.Stamp(readAt.AddDays(3))), ("$a", Db.Stamp(readAt)));
    }

    [Fact]
    public async Task An_old_reading_is_never_sent_and_a_current_one_carries_its_usage_and_why_it_is_blocked()
    {
        await using var ui = new UiFixture();
        var signIns = new ClaudeSignIns(new WorkspaceSettings(ui.Workspace));
        signIns.Add("fresh", Path.Combine(ui.Workspace.Root, "fresh"));
        signIns.Add("stale", Path.Combine(ui.Workspace.Root, "stale"));
        SeedUsage(ui, "fresh", 96, DateTimeOffset.UtcNow.AddMinutes(-2));
        SeedUsage(ui, "stale", 96, DateTimeOffset.UtcNow.AddMinutes(-48));

        var (_, list) = await ui.GetAsync(List);

        var fresh = Row(list, "fresh").GetProperty("usage");
        Assert.Equal(96, fresh.GetProperty("weekPercent").GetDouble());
        Assert.Equal("week", fresh.GetProperty("blocked").GetString());
        Assert.Equal(95, fresh.GetProperty("limitPercent").GetInt32());
        Assert.Equal(JsonValueKind.Null, Row(list, "stale").GetProperty("usage").ValueKind);
    }

    [Fact]
    public async Task The_usage_limit_is_set_from_1_to_100_and_changes_what_is_blocked()
    {
        await using var ui = new UiFixture();
        new ClaudeSignIns(new WorkspaceSettings(ui.Workspace)).Add("fresh", Path.Combine(ui.Workspace.Root, "fresh"));
        SeedUsage(ui, "fresh", 96, DateTimeOffset.UtcNow);

        var (initial, before) = await ui.GetAsync("/api/claude/usage-limit");
        var (zero, _) = await ui.SendAsync(HttpMethod.Put, "/api/claude/usage-limit", new { percent = 0 });
        var (over, _) = await ui.SendAsync(HttpMethod.Put, "/api/claude/usage-limit", new { percent = 101 });
        var (ok, saved) = await ui.SendAsync(HttpMethod.Put, "/api/claude/usage-limit", new { percent = 99 });
        var (_, list) = await ui.GetAsync(List);

        Assert.Equal(HttpStatusCode.OK, initial);
        Assert.Equal(95, before.GetProperty("percent").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, zero);
        Assert.Equal(HttpStatusCode.BadRequest, over);
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(99, saved.GetProperty("percent").GetInt32());
        Assert.Equal(99, new ClaudeSignInRotation(ui.Workspace).UsageLimitPercent);
        Assert.Equal(JsonValueKind.Null, Row(list, "fresh").GetProperty("usage").GetProperty("blocked").ValueKind);
    }

    [Fact]
    public async Task Adding_or_removing_a_sign_in_forgets_its_reading_so_a_reused_name_shows_nothing_of_another_account()
    {
        await using var ui = new UiFixture();
        var signIns = new ClaudeSignIns(new WorkspaceSettings(ui.Workspace));
        signIns.Add("two", Path.Combine(ui.Workspace.Root, "one-account"));
        SeedUsage(ui, "two", 90, DateTimeOffset.UtcNow);

        Assert.True(signIns.Remove("two"));
        signIns.Add("two", Path.Combine(ui.Workspace.Root, "another-account"));

        var (_, list) = await ui.GetAsync(List);
        Assert.Equal(JsonValueKind.Null, Row(list, "two").GetProperty("usage").ValueKind);
        using var connection = ui.Workspace.Open();
        Assert.Empty(Db.Query(connection, r => r.GetString(0), "SELECT name FROM claude_sign_in_usage"));
    }

    [Fact]
    public void The_settings_row_shows_the_usage_and_why_there_is_no_new_run_and_says_so_without_a_reading()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { usageSpan } = await import('./signins.js');
            const shown = usageSpan({ usage: { sessionPercent: 19, sessionResetsAt: '2026-12-30T00:20:00Z', weekPercent: 96, weekResetsAt: '2099-01-04T20:00:00Z', blocked: 'week', limitPercent: 95 } });
            const none = usageSpan({ usage: null });
            console.log(JSON.stringify({
              shown: text(shown),
              why: find(shown, e => e.attrs['data-part'] === 'usage-why').map(text),
              none: text(none),
              noneWhy: find(none, e => e.attrs['data-part'] === 'usage-why').length,
            }));
            """, Api);
        if (r is not { } v) return;
        Assert.Contains("usage: 5 h 19 %", v.GetProperty("shown").GetString());
        Assert.Contains("week 96 %", v.GetProperty("shown").GetString());
        Assert.Contains("no new runs: week at 96 % (limit 95 %)", v.GetProperty("why")[0].GetString());
        Assert.Equal("usage: no current reading, the sign-ins take turns", v.GetProperty("none").GetString());
        Assert.Equal(0, v.GetProperty("noneWhy").GetInt32());
    }

    [Fact]
    public async Task Checking_a_sign_in_that_is_signed_in_puts_it_back_in_the_rotation()
    {
        await using var ui = new UiFixture();
        await ui.PostAsync(List);
        var folder = Folder(ui, "account-1");
        ui.ClaudeAccount.FolderStatus[folder] = new ClaudeAccountView(true, "second@example.com", "max", "max_5x", null);

        var (_, checkedBody) = await ui.PostAsync(List + "/account-1/check");

        Assert.Equal("ready", checkedBody.GetProperty("signIn").GetProperty("state").GetString());
        Assert.Equal("second@example.com", checkedBody.GetProperty("account").GetProperty("email").GetString());
    }

    [Fact]
    public async Task Signing_in_again_opens_the_login_in_the_folder_of_that_sign_in()
    {
        await using var ui = new UiFixture();
        await ui.PostAsync(List);
        ui.ClaudeAccount.LoginFolders.Clear();

        await ui.PostAsync(List + "/account-1/login");
        await ui.PostAsync(List + "/default/login");

        Assert.Equal([Folder(ui, "account-1"), null], ui.ClaudeAccount.LoginFolders);
    }

    [Fact]
    public async Task Removing_a_sign_in_made_by_Add_deletes_its_folder_and_leaves_the_others()
    {
        await using var ui = new UiFixture();
        await ui.PostAsync(List);
        await ui.PostAsync(List);

        var (status, removed) = await ui.SendAsync(HttpMethod.Delete, List + "/account-1");
        var (_, list) = await ui.GetAsync(List);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(removed.GetProperty("folderDeleted").GetBoolean());
        Assert.False(Directory.Exists(Folder(ui, "account-1")));
        Assert.True(Directory.Exists(Folder(ui, "account-2")));
        Assert.Equal(["default", "account-2"], list.EnumerateArray().Select(r => r.GetProperty("name").GetString()!));
    }

    [Fact]
    public async Task Removing_a_sign_in_whose_folder_is_outside_the_sign_ins_root_never_deletes_that_folder()
    {
        await using var ui = new UiFixture();
        var outside = Path.Combine(ui.Workspace.Root, "..", "ap-outside-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, ".credentials.json"), "login");
        try
        {
            new ClaudeSignIns(new WorkspaceSettings(ui.Workspace)).Add("hand-made", Path.GetFullPath(outside));

            var (status, removed) = await ui.SendAsync(HttpMethod.Delete, List + "/hand-made");

            Assert.Equal(HttpStatusCode.OK, status);
            Assert.False(removed.GetProperty("folderDeleted").GetBoolean());
            Assert.True(File.Exists(Path.Combine(outside, ".credentials.json")));
            var (_, list) = await ui.GetAsync(List);
            Assert.Equal(["default"], list.EnumerateArray().Select(r => r.GetProperty("name").GetString()!));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task An_unknown_sign_in_is_a_bad_request()
    {
        await using var ui = new UiFixture();

        var (check, _) = await ui.PostAsync(List + "/nope/check");
        var (remove, _) = await ui.SendAsync(HttpMethod.Delete, List + "/nope");

        Assert.Equal(HttpStatusCode.BadRequest, check);
        Assert.Equal(HttpStatusCode.BadRequest, remove);
    }

    [Fact]
    public void Settings_lists_the_sign_ins_and_offers_Add_a_sign_in()
    {
        var settings = WwwrootFiles.Read("js/settings.js");
        // Its own section "Claude sign-in", not under the collapsed advanced settings; each block is drawn once.
        Assert.Contains("if (id === 'signin') body.append(claudeAccountBlock(key), signInsBlock());", settings);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(settings, @"signInsBlock\(\)"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(settings, @"claudeAccountBlock\(key\)"));
        Assert.Contains("title: 'Claude sign-in'", WwwrootFiles.Read("js/settingsmodel.js"));
        Assert.Contains("sectionById(rest?.[0])", settings); // #/p/<key>/settings/signin opens it
        var js = WwwrootFiles.Read("js/signins.js");
        Assert.Contains("addSignInButton('bt p', 'Add a sign-in'", js);
        Assert.Contains("getJson('/claude/sign-ins')", js);
        Assert.Contains("ask({ title:", js); // removing asks to confirm
        Assert.Contains("danger: true", js);
    }

    private const string Api = """
        export const calls = [];
        export const get = async () => ({});
        export const post = async () => ({});
        export const put = async () => ({});
        export const api = async () => ({});
        """;

    [Fact]
    public void A_sign_in_at_its_limit_is_worded_with_its_reset_time()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { stateText, lastUseText, removeText } = await import('./signins.js');
            const at = new Date(2026, 10, 29, 19, 5, 0);
            console.log(JSON.stringify({
              limit: stateText({ state: 'limit', until: at.toISOString() }),
              out: stateText({ state: 'signed-out' }),
              ready: stateText({ state: 'ready' }),
              never: lastUseText({ lastUse: null }),
              owned: removeText({ name: 'a', configFolder: '/w/a', deletesFolder: true }),
              kept: removeText({ name: 'b', configFolder: '/x/b', deletesFolder: false }),
            }));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal("at limit until 19:05", v.GetProperty("limit").GetString());
        Assert.Equal("signed out", v.GetProperty("out").GetString());
        Assert.Equal("ready", v.GetProperty("ready").GetString());
        Assert.Equal("never used", v.GetProperty("never").GetString());
        Assert.Contains("is deleted", v.GetProperty("owned").GetString());
        Assert.Contains("left as they are", v.GetProperty("kept").GetString());
    }
}
