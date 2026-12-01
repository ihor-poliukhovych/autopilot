using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;

namespace Autopilot.Web.Tests;

/// <summary>The Naming section of the Settings page: the draft, saving, the naming check and the page script.</summary>
public sealed class NamingSettingsTests
{
    private static async Task<JsonObject> LoadDraftAsync(UiFixture ui)
    {
        var (_, current) = await ui.GetAsync("/api/projects/demo/setup");
        return JsonNode.Parse(current.GetRawText())!.AsObject();
    }

    private static ConventionProposal History(IEnumerable<string> commits, IEnumerable<string>? prs = null) =>
        ConventionDetector.Detect(new ConventionInput([], [.. commits], prs is null ? null : [.. prs], ["Shop.sln"]));

    // ----- the draft -----

    [Fact]
    public void The_draft_fills_the_templates_from_the_config_and_writes_them_back()
    {
        var config = new AutopilotConfig { BranchTemplate = "task/{id}", CommitTemplate = "{type}: {subject}", PrTitleTemplate = "{title} #{id}" };

        var draft = ProjectDraft.FromConfig(config, "k", "k", "f", "local");
        var back = draft.ApplyTo(new AutopilotConfig());

        Assert.Equal(("task/{id}", "{type}: {subject}", "{title} #{id}"), (draft.BranchTemplate, draft.CommitTemplate, draft.PrTitleTemplate));
        Assert.Equal(("task/{id}", "{type}: {subject}", "{title} #{id}"), (back.BranchTemplate, back.CommitTemplate, back.PrTitleTemplate));
    }

    [Fact]
    public void An_empty_template_is_stored_as_null_and_a_template_left_out_keeps_the_config_value()
    {
        var current = new AutopilotConfig { BranchTemplate = "task/{id}", CommitTemplate = "{type}: {subject}", PrTitleTemplate = "{title} #{id}" };

        var cleared = new ProjectDraft { BranchTemplate = "", CommitTemplate = "  ", PrTitleTemplate = "x {id}" }.ApplyTo(current);
        var kept = new ProjectDraft().ApplyTo(current);

        Assert.Null(cleared.BranchTemplate);
        Assert.Null(cleared.CommitTemplate);
        Assert.Equal("x {id}", cleared.PrTitleTemplate);
        Assert.Equal(("task/{id}", "{type}: {subject}", "{title} #{id}"), (kept.BranchTemplate, kept.CommitTemplate, kept.PrTitleTemplate));
    }

    // ----- the setup endpoints -----

    [Fact]
    public async Task A_custom_branch_template_round_trips_through_setup_and_the_other_settings_are_unchanged()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = ui.Workspace.ProjectFolder("demo");
        var before = ConfigLoader.Load(ui.RepoFolder, folder);
        Assert.Null((await LoadDraftAsync(ui))["branchTemplate"]);

        var draft = await LoadDraftAsync(ui);
        draft["branchTemplate"] = "feature/{id}-{slug}";
        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);

        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal("feature/{id}-{slug}", (await LoadDraftAsync(ui))["branchTemplate"]!.GetValue<string>());
        var after = ConfigLoader.Load(ui.RepoFolder, folder);
        Assert.Equal("feature/{id}-{slug}", after.BranchTemplate);
        Assert.Equal(JsonSerializer.Serialize(before with { BranchTemplate = "feature/{id}-{slug}" }), JsonSerializer.Serialize(after));
    }

    [Fact]
    public async Task A_saved_template_survives_a_save_that_leaves_it_out_and_an_empty_value_resets_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var folder = ui.Workspace.ProjectFolder("demo");
        var draft = await LoadDraftAsync(ui);
        draft["commitTemplate"] = "{type}: {subject}";
        await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);

        var left = await LoadDraftAsync(ui);
        left.Remove("commitTemplate");
        await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", left);
        Assert.Equal("{type}: {subject}", ConfigLoader.Load(ui.RepoFolder, folder).CommitTemplate);

        var reset = await LoadDraftAsync(ui);
        reset["commitTemplate"] = "";
        var (status, _) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", reset);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Null(ConfigLoader.Load(ui.RepoFolder, folder).CommitTemplate);
    }

    [Theory]
    [InlineData("branchTemplate", "task/{id", "unbalanced brace")]
    [InlineData("branchTemplate", "task/{id}-{bogus}", "unknown placeholder {bogus}")]
    [InlineData("branchTemplate", "task/{slug}", "no {id}")]
    [InlineData("commitTemplate", "{type: {subject}", "unbalanced brace")]
    [InlineData("prTitleTemplate", "[x] {gone}", "unknown placeholder {gone}")]
    [InlineData("branchTemplate", "my branch/{id}", "git refuses")]
    public async Task An_invalid_template_is_refused_with_the_validation_message_and_nothing_is_written(string field, string value, string expected)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var path = Path.Combine(ui.Workspace.ProjectFolder("demo"), "autopilot.json");
        var before = File.ReadAllText(path);
        var draft = await LoadDraftAsync(ui);
        draft[field] = value;

        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(body.GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains(expected, StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllText(path));
    }

    // ----- the naming check -----

    [Fact]
    public void The_check_returns_the_template_in_effect_and_a_sample_result()
    {
        var plain = NamingViews.Check(new AutopilotConfig(), null);
        var custom = NamingViews.Check(new AutopilotConfig { BranchTemplate = "feature/{id}-{slug}", CommitTemplate = "{type}: {subject}" }, null);

        Assert.Equal("autopilot/{id}", plain.Parts[0].Template);
        Assert.Equal("autopilot/42", plain.Parts[0].Example);
        Assert.Equal("[autopilot] {title}", plain.Parts[2].Template);
        Assert.Equal("[autopilot] Add retry to the upload client", plain.Parts[2].Example);
        Assert.Equal("feature/42-add-retry-to-the-upload-client", custom.Parts[0].Example);
        Assert.Equal("fix: Add retry to the upload client", custom.Parts[1].Example);
        Assert.True(custom.Passed);
    }

    [Theory]
    [InlineData("task/{id}.lock")]
    [InlineData("task/{id}/")]
    [InlineData("task/{id}~x")]
    [InlineData("task/{id}^x")]
    [InlineData("task/{id}:x")]
    [InlineData("task/{id}..x")]
    [InlineData("my task/{id}")]
    [InlineData("task/{id}-{title}")]
    public void A_branch_that_is_not_a_legal_git_ref_name_is_a_problem(string template)
    {
        var check = NamingViews.Check(new AutopilotConfig { BranchTemplate = template }, null);

        Assert.False(check.Passed);
        Assert.Contains(check.Parts[0].Problems, p => p.Contains("git refuses", StringComparison.Ordinal));
    }

    [Fact]
    public void A_commit_or_title_template_that_differs_from_the_history_is_a_warning_and_does_not_fail_the_check()
    {
        var hashed = Enumerable.Range(1, 8).Select(n => $"#{n} change number {n}").ToList();
        var history = History(hashed, hashed);

        var plain = NamingViews.Check(new AutopilotConfig(), history);
        var matching = NamingViews.Check(new AutopilotConfig { CommitTemplate = "#{id} {subject}", PrTitleTemplate = "#{id} {title}" }, history);

        Assert.Contains(plain.Parts[1].Warnings, w => w.Contains("#<id> <subject>", StringComparison.Ordinal));
        Assert.Contains(plain.Parts[2].Warnings, w => w.Contains("#<id> <subject>", StringComparison.Ordinal));
        Assert.Empty(plain.Parts[0].Warnings);
        Assert.True(plain.Passed);
        Assert.Empty(matching.Parts[1].Warnings);
        Assert.Empty(matching.Parts[2].Warnings);
    }

    [Fact]
    public void Without_history_the_check_gives_no_warning()
    {
        var check = NamingViews.Check(new AutopilotConfig(), History([]));

        Assert.False(check.HasHistory);
        Assert.All(check.Parts, p => Assert.Empty(p.Warnings));
    }

    [Fact]
    public async Task The_check_endpoint_validates_the_draft_and_has_no_warning_for_a_folder_without_history()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var draft = await LoadDraftAsync(ui);
        draft["branchTemplate"] = "task/{id}.lock";
        draft["commitTemplate"] = "{type}: {subject}";

        var (status, body) = await ui.PostAsync("/api/projects/demo/setup/naming-check", draft);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("passed").GetBoolean());
        var parts = body.GetProperty("parts");
        Assert.Equal("task/{id}.lock", parts[0].GetProperty("template").GetString());
        Assert.Equal("task/42.lock", parts[0].GetProperty("example").GetString());
        Assert.NotEmpty(parts[0].GetProperty("problems").EnumerateArray());
        Assert.Equal("fix: Add retry to the upload client", parts[1].GetProperty("example").GetString());
        Assert.All(parts.EnumerateArray(), p => Assert.Empty(p.GetProperty("warnings").EnumerateArray()));
    }

    // ----- the page -----

    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }

    [Fact]
    public void Settings_has_a_Naming_group_with_the_naming_block_and_its_own_check()
    {
        var js = File.ReadAllText(Wwwroot("js/settings.js"));
        var naming = File.ReadAllText(Wwwroot("js/naming.js"));

        Assert.Contains("{ id: 'naming', title: 'Naming', steps: [] }", js);
        Assert.Contains("settingsNamingBlock(draft, { projectKey: key })", js);
        Assert.Contains("/setup/naming-check", naming);
        Assert.Contains("'Check'", naming);
        Assert.Contains("Reset to default", naming);
    }

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.kids = []; this.value = ''; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.cls = String(v); }
          get className() { return this.cls || ''; }
          append(...k) { this.kids.push(...k); }
          replaceChildren() { this.kids = []; }
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e && e.attrs && pred(e)) out.push(e); ((e && e.kids) || []).forEach(k => find(k, pred, out)); return out; };
        const part = (e, name) => find(e, x => x.attrs['data-part'] === name).map(text);
        globalThis.Node = FakeEl;
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }) };
        const { settingsNamingBlock, PLACEHOLDERS } = await import('./naming.js');
        const tick = () => new Promise(r => setTimeout(r, 0));

        const preview = async body => ({ valid: true, parts: ['branchTemplate', 'commitTemplate', 'prTitleTemplate'].map(s => ({ setting: s, example: (body[s] || 'default').replace('{id}', '42'), problems: [] })) });
        const checks = [];
        const check = async body => { checks.push(body); return { passed: true, hasHistory: true, parts: [
          { setting: 'branchTemplate', template: 'x/{id}', example: 'x/42', problems: [], warnings: [] },
          { setting: 'commitTemplate', template: '(plain)', example: 'Add', problems: [], warnings: ['differs from the history'] },
          { setting: 'prTitleTemplate', template: '{title}', example: 'Add', problems: [], warnings: [] }] }; };

        const draft = { branchTemplate: 'feature/{id}', commitTemplate: null, prTitleTemplate: null };
        const view = settingsNamingBlock(draft, { projectKey: 'demo', preview, check });
        await tick();
        const loaded = { example: part(view, 'naming-example')[0], input: find(view, e => e.attrs['data-part'] === 'naming-branchTemplate')[0].value };

        const input = find(view, e => e.attrs['data-part'] === 'naming-commitTemplate')[0];
        input.value = ' {type}: {subject} ';
        input.listeners.input(); await tick();
        const typed = { draft: draft.commitTemplate };

        find(view, e => e.attrs['data-part'] === 'naming-reset-branchTemplate')[0].listeners.click(); await tick();
        const reset = { draft: draft.branchTemplate, input: find(view, e => e.attrs['data-part'] === 'naming-branchTemplate')[0].value, example: part(view, 'naming-example')[0] };

        find(view, e => e.attrs['data-part'] === 'naming-check')[0].listeners.click(); await tick();
        const result = part(view, 'naming-check-result')[0];

        console.log(JSON.stringify({ placeholders: PLACEHOLDERS, loaded, typed, reset, sent: checks[0], result }));
        """;

    private static JsonElement? RunNode()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-naming-set-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), "export const get = async () => ({}); export const post = async () => ({}); export const put = async () => ({});");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "naming.js", "dom.js" })
                File.Copy(Wwwroot("js/" + name), Path.Combine(work, name));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (Win32Exception) { return null; }
            using (process)
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error.Result);
                return JsonDocument.Parse(output).RootElement.Clone();
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void The_block_shows_the_placeholders_a_live_example_a_reset_that_clears_the_value_and_a_check()
    {
        if (RunNode() is not { } r) return;

        Assert.Equal(["{id}", "{slug}", "{subject}", "{type}", "{title}"], r.GetProperty("placeholders").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("feature/{id}", r.GetProperty("loaded").GetProperty("input").GetString());
        Assert.Equal("{type}: {subject}", r.GetProperty("typed").GetProperty("draft").GetString());
        Assert.Equal("", r.GetProperty("reset").GetProperty("draft").GetString());
        Assert.Equal("", r.GetProperty("reset").GetProperty("input").GetString());
        Assert.Equal("default",r.GetProperty("reset").GetProperty("example").GetString());
        Assert.Equal("", r.GetProperty("sent").GetProperty("branchTemplate").GetString());
        Assert.Contains("differs from the history", r.GetProperty("result").GetString());
    }
}
