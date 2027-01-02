using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The saved draft and the leave guard of the add-project wizard. The page tests run the real js/wizard.js in Node
/// (tests/Autopilot.Web.Tests/js/wizard-harness.mjs); the store tests run js/wizard-draft.js on its own.
/// When Node is not installed the checks cannot run and each test returns without asserting.
/// </summary>
public sealed class WizardDraftTests
{
    private static JsonElement? Page(string scenario) => TasksHarness.Run(scenario, "wizard-harness.mjs");

    private static JsonElement? Store(string body)
    {
        var uri = new Uri(WwwrootFiles.FullPath("js/wizard-draft.js")).AbsoluteUri;
        var script = "const memStore = () => { const m = new Map(); return { m, getItem: k => m.has(k) ? m.get(k) : null, setItem: (k, v) => m.set(k, String(v)), removeItem: k => m.delete(k) }; };\n"
            + $"const D = await import('{uri}');\n{body}";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    [Fact]
    public void Draft_key_is_the_same_for_one_folder_typed_in_different_ways()
    {
        if (Store("console.log(JSON.stringify([D.draftKey('C:\\\\Code\\\\App\\\\'), D.draftKey(' c:/code/app '), D.draftKey('/home/me/app//')]));") is not { } r) return;
        Assert.Equal("[\"autopilot.wizard.draft:c:/code/app\",\"autopilot.wizard.draft:c:/code/app\",\"autopilot.wizard.draft:/home/me/app\"]", r.GetRawText());
    }

    [Fact]
    public void Store_saves_loads_and_removes_a_draft_and_remembers_the_last_folder()
    {
        if (Store("const s = memStore(); const d = D.createDraftStore({ storage: s }); d.save('C:\\\\App', { draft: { key: 'a' }, mode: 'review', checks: [[6, { passed: true }]] });"
            + "const o = [d.load('c:/app').draft.key, d.load('c:/app').checks[0][0], d.lastFolder(), d.load('c:/other')]; d.remove('c:/app/'); o.push(d.load('C:\\\\App'), d.lastFolder(), s.m.size);"
            + "console.log(JSON.stringify(o));") is not { } r) return;
        Assert.Equal("[\"a\",6,\"C:\\\\App\",null,null,\"\",0]", r.GetRawText());
    }

    [Fact]
    public void Store_keeps_the_draft_in_memory_when_localStorage_is_unavailable_or_full()
    {
        if (Store("const full = { getItem: () => null, setItem() { throw new Error('QuotaExceededError'); }, removeItem() {} };"
            + "const a = D.createDraftStore({ storage: full }); const okA = a.save('/x', { draft: { key: 'x' } });"
            + "Object.defineProperty(globalThis, 'localStorage', { get() { throw new Error('SecurityError'); }, configurable: true });"
            + "const b = D.createDraftStore(); const okB = b.save('/y', { draft: { key: 'y' } });"
            + "const o = [okA, a.load('/x').draft.key, a.lastFolder(), okB, b.load('/y').draft.key, b.lastFolder()]; b.remove('/y'); o.push(b.load('/y'));"
            + "console.log(JSON.stringify(o));") is not { } r) return;
        Assert.Equal("[false,\"x\",\"/x\",false,\"y\",\"/y\",null]", r.GetRawText());
    }

    [Fact]
    public void After_an_analysis_the_draft_is_saved_every_edit_saves_again_and_it_is_restored_without_a_new_analysis()
    {
        if (Page("save-restore-create") is not { } r) return;
        Assert.False(r.GetProperty("offerAtFirst").GetBoolean());
        var first = r.GetProperty("first");
        Assert.Equal("advanced", r.GetProperty("firstMode").GetString()); // the default after an analysis
        Assert.Equal("review", first.GetProperty("mode").GetString());
        Assert.Equal("C:\\code\\Demo\\", first.GetProperty("folder").GetString());
        Assert.Equal("Demo", first.GetProperty("displayName").GetString());
        Assert.True(first.GetProperty("hasAnalysis").GetBoolean());
        Assert.Equal("[6]", first.GetProperty("checkSteps").GetRawText());
        Assert.Equal("Edited name", r.GetProperty("afterEdit").GetString());

        var before = r.GetProperty("before");
        var restored = r.GetProperty("restored");
        Assert.Equal(1, before.GetProperty("analyze").GetInt32());
        Assert.Equal(1, before.GetProperty("checks").GetInt32());
        Assert.Equal(1, restored.GetProperty("analyze").GetInt32());
        Assert.Equal(1, restored.GetProperty("checks").GetInt32());
        Assert.Equal("Edited name", restored.GetProperty("displayName").GetString());
        Assert.True(restored.GetProperty("fromEarlier").GetBoolean());
        Assert.True(restored.GetProperty("earlierRound").GetBoolean());
        Assert.True(restored.GetProperty("createEnabled").GetBoolean());
    }

    [Fact]
    public void Create_runs_the_checks_again_then_deletes_the_saved_draft_and_removes_the_guard()
    {
        if (Page("save-restore-create") is not { } r) return;
        var after = r.GetProperty("afterCreate");
        Assert.Equal(2, after.GetProperty("checks").GetInt32());
        Assert.Equal(1, after.GetProperty("projects").GetInt32());
        Assert.Equal("[\"POST /wizard/check\",\"POST /projects\"]", after.GetProperty("order").GetRawText());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("saved").ValueKind);
        Assert.Equal(JsonValueKind.Null, after.GetProperty("last").ValueKind);
        Assert.Equal(1, after.GetProperty("listeners").GetInt32()); // only the fake router is left
        Assert.Equal("[\"p/demo/tasks\"]", after.GetProperty("goes").GetRawText());
    }

    [Fact]
    public void The_continue_action_is_offered_for_the_typed_folder()
    {
        if (Page("typed-folder") is not { } r) return;
        Assert.False(r.GetProperty("offerEmpty").GetBoolean());
        Assert.False(r.GetProperty("offerOther").GetBoolean());
        Assert.True(r.GetProperty("offerTyped").GetBoolean());
    }

    [Fact]
    public void Leaving_asks_only_while_there_is_an_unsaved_draft_and_declining_keeps_the_wizard()
    {
        if (Page("guard") is not { } r) return;
        Assert.False(r.GetProperty("folderUnload").GetBoolean());
        var folder = r.GetProperty("folderStep");
        Assert.Equal(0, folder.GetProperty("asked").GetInt32());
        Assert.Equal("#/projects", folder.GetProperty("hash").GetString());
        Assert.Equal(1, folder.GetProperty("routed").GetInt32());

        Assert.True(r.GetProperty("reviewUnload").GetBoolean());
        var declined = r.GetProperty("declined");
        Assert.Equal(1, declined.GetProperty("asked").GetInt32());
        Assert.Equal("#/new", declined.GetProperty("hash").GetString());
        Assert.Equal(1, declined.GetProperty("routed").GetInt32());
        Assert.Equal("Mine", declined.GetProperty("displayName").GetString());
        Assert.True(declined.GetProperty("stillMounted").GetBoolean());

        var confirmed = r.GetProperty("confirmed");
        Assert.Equal(2, confirmed.GetProperty("asked").GetInt32());
        Assert.Equal("#/projects", confirmed.GetProperty("hash").GetString());
        Assert.Equal(2, confirmed.GetProperty("routed").GetInt32());
        Assert.Equal(1, confirmed.GetProperty("listeners").GetInt32());
        Assert.Equal("Mine", r.GetProperty("kept").GetString());
    }

    [Fact]
    public void Start_again_deletes_the_saved_draft_and_ends_the_guard()
    {
        if (Page("start-again") is not { } r) return;
        Assert.True(r.GetProperty("before").GetBoolean());
        Assert.Equal(JsonValueKind.Null, r.GetProperty("after").ValueKind);
        Assert.True(r.GetProperty("folderStep").GetBoolean());
        Assert.False(r.GetProperty("offer").GetBoolean());
        Assert.False(r.GetProperty("unload").GetBoolean());
    }

    [Fact]
    public void A_full_localStorage_does_not_break_the_wizard_and_the_draft_stays_in_memory()
    {
        if (Page("quota") is not { } r) return;
        Assert.True(r.GetProperty("review").GetBoolean());
        Assert.Equal(0, r.GetProperty("stored").GetInt32());
        Assert.True(r.GetProperty("offer").GetBoolean());
        Assert.Equal("In memory", r.GetProperty("displayName").GetString());
        Assert.Equal(1, r.GetProperty("analyze").GetInt32());
    }
}
