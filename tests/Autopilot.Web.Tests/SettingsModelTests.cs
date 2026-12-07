using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The model behind the sectioned Settings page (settingsmodel.js, run in Node; skipped when Node is missing) and the shared wizard steps.</summary>
public sealed class SettingsModelTests
{
    private const string Script = """
        const { SECTIONS, createSettingsModel } = await import('./settingsmodel.js');
        const make = () => ({
          repositoryFolder: 'C:\\code\\app', key: 'app', displayName: 'App', baseBranch: 'main',
          buildCommand: 'dotnet build', testCommand: 'dotnet test', writablePaths: ['src/**'], riskPaths: [], testPaths: [], context: [], trust: 'low',
          taskSource: 'azure-devops',
          ado: { organizationUrl: 'https://dev.azure.com/o', project: 'p', repository: 'r', auth: 'pat', query: '', tokenVariable: 'AUTOPILOT_PAT', tenantVariable: '', clientIdVariable: '', clientSecretVariable: '' },
          identity: { name: 'Autopilot', email: 'a@localhost' }, maxFilesChanged: 6, maxSourceLinesChanged: 150, branchTemplate: 'autopilot/{id}',
        });

        // 1. the base branch dirties and saves only General
        const d1 = make(); const m1 = createSettingsModel(d1);
        const cleanAtStart = m1.dirtySections();
        d1.baseBranch = 'develop';
        d1.buildCommand = 'dotnet build -c Release'; // an unsaved edit in another section
        const dirtyBoth = m1.dirtySections();
        const general = m1.sectionPayload('general');
        const generalSaved = { baseBranch: general.baseBranch, buildCommand: general.buildCommand };
        m1.markSaved('general');
        const afterSave = m1.dirtySections();
        m1.undo('build');
        const afterUndo = { build: d1.buildCommand, dirty: m1.dirtySections() };

        // 2. the Azure DevOps variable names count as dirty and travel in the payload
        const names = ['tokenVariable', 'tenantVariable', 'clientIdVariable', 'clientSecretVariable'];
        const ado = {};
        for (const n of names) {
          const d = make(); const m = createSettingsModel(d);
          d.ado[n] = 'AUTOPILOT_X';
          ado[n] = { dirty: m.dirtySections(), sent: m.sectionPayload('tasks').ado[n], notInGeneral: m.sectionPayload('general').ado[n] };
        }

        // 3. status chips and the rest-of-settings section
        const d3 = make(); const m3 = createSettingsModel(d3);
        const okChip = m3.status('general');
        d3.baseBranch = ''; const attention = m3.status('general');
        d3.repositoryFolder = ''; d3.key = ''; const notSet = m3.status('general');
        const d4 = make(); const m4 = createSettingsModel(d4);
        d4.branchTemplate = 'x/{id}';
        const naming = { dirty: m4.dirtySections(), sent: m4.sectionPayload('advanced').branchTemplate, generalSent: m4.sectionPayload('general').branchTemplate };

        // 5. raw JSON of Advanced
        const d5 = make(); const m5 = createSettingsModel(d5);
        const shown = JSON.parse(m5.rawJson());
        const okApply = m5.applyRawJson(JSON.stringify({ branchTemplate: 'x/{id}' }));
        const applied = { branchTemplate: d5.branchTemplate };
        const rawDirty = m5.dirtySections();
        const badJson = m5.applyRawJson('{nope').ok;
        const foreign = m5.applyRawJson(JSON.stringify({ baseBranch: 'evil' })).ok;
        const d6 = make(); const m6 = createSettingsModel(d6); d6.repoAssets = { include: ['x'] };
        const raw = { shown, applied, dirty: rawDirty, badJson, foreign, baseBranchAfter: d5.baseBranch, repoAssetsDirty: m6.dirtySections() };

        // 7. keys removed or added in Advanced
        const d7 = make(); d7.extra = 'x'; const m7 = createSettingsModel(d7);
        m7.applyRawJson(JSON.stringify({ branchTemplate: 'autopilot/{id}' })); // removes `extra`
        const removedDirty = m7.dirtySections();
        const removedSent = 'extra' in m7.sectionPayload('advanced');
        m7.markSaved('advanced');
        const removedAfterSave = { dirty: m7.dirtySections(), savedHas: 'extra' in m7.saved() };
        const d8 = make(); const m8 = createSettingsModel(d8); d8.extra = 'new';
        const addedDirty = m8.dirtySections();
        m8.undo('advanced');
        const addedUndo = { has: 'extra' in d8, dirty: m8.dirtySections() };
        const d9 = make(); d9.extra = 'x'; const m9 = createSettingsModel(d9);
        m9.applyRawJson('{}'); m9.undo('advanced');
        const removedUndo = d9.extra;
        const keys = { removedDirty, removedSent, removedAfterSave, addedDirty, addedUndo, removedUndo };

        // 10. the gate preset and the test lines limit belong to Agent and travel in its payload only
        const d10 = make(); const m10 = createSettingsModel(d10);
        d10.gatePreset = 'large'; d10.maxTestLinesChanged = 2000;
        const gate = { dirty: m10.dirtySections(), preset: m10.sectionPayload('agent').gatePreset, tests: m10.sectionPayload('agent').maxTestLinesChanged, general: m10.sectionPayload('general').gatePreset ?? null };

        console.log(JSON.stringify({ gate, keys, raw, cleanAtStart, dirtyBoth, generalSaved, afterSave, afterUndo, ado, okChip, attention, notSet, naming, ids: SECTIONS.map(s => s.id) }));
        """;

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

    private static JsonElement? RunNode()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-settings-model-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            File.Copy(Wwwroot("js/settingsmodel.js"), Path.Combine(work, "settingsmodel.js"));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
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

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void The_gate_preset_and_test_lines_limit_dirty_and_save_with_the_Agent_section()
    {
        if (RunNode() is not { } r) return;
        var gate = r.GetProperty("gate");
        Assert.Equal(["agent"], Strings(gate.GetProperty("dirty")));
        Assert.Equal("large", gate.GetProperty("preset").GetString());
        Assert.Equal(2000, gate.GetProperty("tests").GetInt32());
        Assert.Equal(JsonValueKind.Null, gate.GetProperty("general").ValueKind);
    }

    [Fact]
    public void Changing_the_base_branch_dirties_and_saves_only_General()
    {
        if (RunNode() is not { } r) return;
        Assert.Empty(Strings(r.GetProperty("cleanAtStart")));
        Assert.Equal(["general", "build"], Strings(r.GetProperty("dirtyBoth")));
        var saved = r.GetProperty("generalSaved");
        Assert.Equal("develop", saved.GetProperty("baseBranch").GetString());
        Assert.Equal("dotnet build", saved.GetProperty("buildCommand").GetString()); // the unsaved Build edit is not sent
        Assert.Equal(["build"], Strings(r.GetProperty("afterSave")));
        var undo = r.GetProperty("afterUndo");
        Assert.Equal("dotnet build", undo.GetProperty("build").GetString());
        Assert.Empty(Strings(undo.GetProperty("dirty")));
    }

    [Theory]
    [InlineData("tokenVariable")]
    [InlineData("tenantVariable")]
    [InlineData("clientIdVariable")]
    [InlineData("clientSecretVariable")]
    public void Azure_DevOps_variable_names_are_dirty_and_in_the_tasks_payload(string name)
    {
        if (RunNode() is not { } r) return;
        var ado = r.GetProperty("ado").GetProperty(name);
        Assert.Equal(["tasks"], Strings(ado.GetProperty("dirty")));
        Assert.Equal("AUTOPILOT_X", ado.GetProperty("sent").GetString());
        Assert.NotEqual("AUTOPILOT_X", ado.GetProperty("notInGeneral").GetString());
    }

    [Fact]
    public void Status_chip_reads_ok_needs_attention_or_not_set_and_other_settings_fall_into_Advanced()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal("ok", r.GetProperty("okChip").GetString());
        Assert.Equal("attention", r.GetProperty("attention").GetString());
        Assert.Equal("notset", r.GetProperty("notSet").GetString());
        var naming = r.GetProperty("naming");
        Assert.Equal(["advanced"], Strings(naming.GetProperty("dirty")));
        Assert.Equal("x/{id}", naming.GetProperty("sent").GetString());
        Assert.NotEqual("x/{id}", naming.GetProperty("generalSent").GetString());
        Assert.Equal(["general", "build", "access", "tasks", "pool", "releases", "agent", "context", "advanced"], Strings(r.GetProperty("ids")));
    }

    [Fact]
    public void Raw_JSON_edits_only_Advanced_keys_and_other_sections_are_refused()
    {
        if (RunNode() is not { } r) return;
        var raw = r.GetProperty("raw");
        Assert.Equal("autopilot/{id}", raw.GetProperty("shown").GetProperty("branchTemplate").GetString());
        Assert.False(raw.GetProperty("shown").TryGetProperty("baseBranch", out _)); // General's setting is not in the Advanced JSON
        Assert.Equal("x/{id}", raw.GetProperty("applied").GetProperty("branchTemplate").GetString());
        Assert.Equal(["advanced"], Strings(raw.GetProperty("dirty")));
        Assert.False(raw.GetProperty("badJson").GetBoolean());
        Assert.False(raw.GetProperty("foreign").GetBoolean());
        Assert.Equal("main", raw.GetProperty("baseBranchAfter").GetString());
        Assert.Equal(["context"], Strings(raw.GetProperty("repoAssetsDirty")));
    }

    [Fact]
    public void Keys_removed_or_added_in_Advanced_are_saved_marked_saved_and_undone()
    {
        if (RunNode() is not { } r) return;
        var k = r.GetProperty("keys");
        Assert.Equal(["advanced"], Strings(k.GetProperty("removedDirty")));
        Assert.False(k.GetProperty("removedSent").GetBoolean());
        Assert.Empty(Strings(k.GetProperty("removedAfterSave").GetProperty("dirty")));
        Assert.False(k.GetProperty("removedAfterSave").GetProperty("savedHas").GetBoolean());
        Assert.Equal(["advanced"], Strings(k.GetProperty("addedDirty")));
        Assert.False(k.GetProperty("addedUndo").GetProperty("has").GetBoolean());
        Assert.Empty(Strings(k.GetProperty("addedUndo").GetProperty("dirty")));
        Assert.Equal("x", k.GetProperty("removedUndo").GetString()); // undo brings a removed key back
    }

    [Fact]
    public void Agent_section_keeps_the_model_pickers_and_the_effort_and_effective_model_panel_and_Advanced_is_collapsed()
    {
        var settings = File.ReadAllText(Wwwroot("js/settings.js"));
        var model = File.ReadAllText(Wwwroot("js/settingsmodel.js"));
        var form = File.ReadAllText(Wwwroot("js/setupform.js"));
        // The pickers (modelsSection) and the effort / effective-model panel (modelPanel) sit in the Agent section, saved with it.
        Assert.Contains("modelsSection(draft, knownModels, { projectKey: key })", settings);
        Assert.Contains("modelPanel({ url: `${base(key)}/models`, level: 'project' })", settings);
        Assert.Contains("'triage.model', 'implementer.model', 'reviewer.model', 'masterModel'", model);
        Assert.Contains("MODEL_FIELDS.map(f => modelIdProblem(", settings);
        Assert.Contains("export function modelsSection", form);
        var panel = File.ReadAllText(Wwwroot("js/modelpanel.js"));
        Assert.Contains("'Effort'", panel);
        Assert.Contains("effortSource", panel);
        // Context and skills is its own section; Advanced starts collapsed (a details without `open`) and has a raw JSON view.
        Assert.Contains("id: 'context', title: 'Context and skills'", model);
        Assert.Contains("repoAssetsBlock(draft", settings);
        Assert.Matches(@"h\('details', \{ class: 'set-more set-advanced'[^)]*\}, h\('summary', \{\}, 'Show advanced settings'\)", settings);
        Assert.DoesNotContain("set-advanced', open", settings);
        Assert.Contains("'Raw JSON'", settings);
    }

    [Fact]
    public void Live_checks_run_only_when_a_button_is_pressed_never_on_page_load_or_section_open()
    {
        var settings = File.ReadAllText(Wwwroot("js/settings.js"));
        // The only read on page load is the setup draft; the model list is read only when the Agent section opens.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(settings, @"await get\(`\$\{base\(key\)\}/setup`\)"));
        // Checks, detection and the Azure DevOps preview are started from a click handler, never from open() or render().
        Assert.Matches(@"checkBtn\.addEventListener\('click', \(\) => busy\(checkBtn, \(\) => runChecks\(", settings);
        Assert.Matches(@"detectBtn\.addEventListener\('click', \(\) => busy\(detectBtn, async \(\) => \{\s*try \{ detected = detectedFrom\(await post\('/wizard/analyze'", settings);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(settings, @"runChecks\(")); // only the call in the click handler
        var form = File.ReadAllText(Wwwroot("js/setupform.js"));
        var step4 = form[form.IndexOf("id: 4, title: 'Task source'", StringComparison.Ordinal)..];
        step4 = step4[..step4.IndexOf("id: 5", StringComparison.Ordinal)];
        // The preview request lives inside showPage, which only the buttons call.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(step4, @"post\('/wizard/azure-devops/preview'"));
        Assert.DoesNotMatch(@"(?m)^\s*showPage\(", step4);
    }

    [Fact]
    public void Settings_and_the_wizard_share_the_STEPS_components_from_setupform()
    {
        var settings = File.ReadAllText(Wwwroot("js/settings.js"));
        var wizard = File.ReadAllText(Wwwroot("js/wizard.js"));
        Assert.Matches(@"import \{[^}]*\bSTEPS\b[^}]*\} from './setupform.js'", settings);
        Assert.Matches(@"import \{[^}]*\bSTEPS\b[^}]*\} from './setupform.js'", wizard);
        // The section bodies are the steps' own build functions, picked by the step ids the model lists.
        Assert.Contains("STEPS.find(d => d.id === stepId)", settings);
        Assert.Contains("def.build(draft, { mode: 'edit', projectKey: key })", settings);
        Assert.Contains("steps: [1]", File.ReadAllText(Wwwroot("js/settingsmodel.js")));
    }
}
