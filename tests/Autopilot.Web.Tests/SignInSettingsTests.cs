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
