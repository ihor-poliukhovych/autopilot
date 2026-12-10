using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// #859: the Settings page shows no Save before something changed. After a change one bar under the section names the
/// changes, with a quiet Discard and one blue Save, and the changed field gets a blue border. Runs the real settings.js in
/// Node (js/settings-harness.mjs). Without Node the tests fail: they must never pass without checking anything.
/// </summary>
public sealed class SettingsSaveBarTests
{
    private static JsonElement Run(string scenario)
    {
        var harness = KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "settings-harness.mjs");
        var js = KnowledgePageTests.Find("src", "Autopilot.Web", "wwwroot", "js");
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { harness, scenario, js }) info.ArgumentList.Add(arg);
        Process process;
        try { process = Process.Start(info)!; }
        catch (Win32Exception e) { throw new Xunit.Sdk.XunitException("Node is required to run the Settings checks and was not found: " + e.Message); }
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error.Result);
            return JsonDocument.Parse(output).RootElement.Clone();
        }
    }

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void No_Save_shows_until_a_field_changes_then_one_bar_has_a_quiet_Discard_and_one_blue_Save()
    {
        var r = Run("bar");
        var before = r.GetProperty("before");
        Assert.Empty(Strings(before.GetProperty("saves")));
        Assert.Empty(Strings(before.GetProperty("blue")));
        Assert.Equal(JsonValueKind.Null, before.GetProperty("bar").ValueKind);

        var one = r.GetProperty("one");
        Assert.Equal(["Save"], Strings(one.GetProperty("blue")));
        Assert.Equal(["Save"], Strings(one.GetProperty("saves")));
        Assert.StartsWith("1 unsaved change: Base branch", one.GetProperty("bar").GetString());
        Assert.Equal(["bt g|Discard", "bt p|Save"], Strings(one.GetProperty("barButtons")));
        Assert.Equal(["Base branch"], Strings(one.GetProperty("changed")));

        // The project name has no Save of its own: its change joins the same bar.
        var two = r.GetProperty("two");
        Assert.Equal(["Save"], Strings(two.GetProperty("blue")));
        Assert.StartsWith("2 unsaved changes: Project name, Base branch", two.GetProperty("bar").GetString());
        Assert.Equal(["project-display-name", "Base branch"], Strings(two.GetProperty("changed")));
    }

    [Fact]
    public void Discard_restores_the_values_and_Save_sends_the_change_and_hides_the_bar()
    {
        var r = Run("bar");
        var discarded = r.GetProperty("discarded");
        Assert.True(discarded.GetProperty("sameButton").GetBoolean(), "the field's change event on blur must not replace the Discard being clicked");
        Assert.Equal("main", discarded.GetProperty("branch").GetString());
        Assert.Equal("main", discarded.GetProperty("draftBranch").GetString());
        Assert.Equal("Demo", discarded.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, discarded.GetProperty("bar").ValueKind);
        Assert.Empty(Strings(discarded.GetProperty("changed")));
        Assert.Empty(Strings(discarded.GetProperty("saves")));

        var saved = r.GetProperty("saved");
        Assert.Equal(["PUT /api/projects/demo/setup release"], Strings(saved.GetProperty("sent")));
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("bar").ValueKind);
        Assert.Empty(Strings(saved.GetProperty("saves")));
    }

    [Fact]
    public void An_unsaved_query_says_the_import_uses_the_saved_one_until_it_is_saved()
    {
        var r = Run("ado-query");
        Assert.Equal("Signed in as Ada Agent (ada@contoso.com)", r.GetProperty("account").GetString());
        Assert.True(r.GetProperty("before").GetBoolean());
        Assert.False(r.GetProperty("changed").GetProperty("hidden").GetBoolean());
        Assert.StartsWith("Not saved yet: the import still uses the saved query", r.GetProperty("changed").GetProperty("text").GetString());
        Assert.True(r.GetProperty("after").GetBoolean());
        Assert.Equal("MINE", r.GetProperty("savedQuery").GetString());
    }

    [Fact]
    public void Check_and_Detect_from_the_repository_are_quiet_helpers()
    {
        var r = Run("bar");
        Assert.Equal(["bt g|Check", "bt g|Detect from the repository"], Strings(r.GetProperty("helpers")));
    }

    [Fact]
    public void Access_and_safety_shows_Risk_paths_Test_files_and_Context_documents_under_More_options()
    {
        var r = Run("access");
        Assert.True(r.GetProperty("more").GetBoolean(), "the More options block must be on the page");
        Assert.Equal(["Risk paths", "Test files", "Context documents"], Strings(r.GetProperty("inMore")));
    }
}
