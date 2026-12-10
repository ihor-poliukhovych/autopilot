using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Defaults, reset, detected badges and the risky-switch confirms of the Settings sections (settingsrules.js, run in Node; skipped when Node is missing).</summary>
public sealed class SettingsRulesTests
{
    private const string Script = """
        const rules = await import('./settingsrules.js');
        const { createSettingsModel } = await import('./settingsmodel.js');
        const make = () => ({ baseBranch: 'main', buildCommand: 'dotnet build', testCommand: 'dotnet test', writablePaths: ['src/**'], riskPaths: [], testPaths: [], context: [], trust: 'ask' });
        const R = id => rules.rulesOf('access').find(r => r.path === id);

        // wide patterns
        const wide = ['**', '*', '**/*', './**', '/**', '.', '**/*.*'].map(rules.isWidePattern);
        const narrow = ['src/**', 'tests/**', 'src/*.cs', '**/*.test.ts'].map(rules.isWidePattern);

        // warnings only for newly turned on switches, and only in Access and safety
        const d1 = make(); const m1 = createSettingsModel(d1);
        const none = rules.riskWarnings('access', d1, m1.saved()).map(w => w.id);
        d1.writablePaths = ['src/**', '**']; d1.trust = 'high';
        const both = rules.riskWarnings('access', d1, m1.saved()).map(w => w.id);
        const otherSection = rules.riskWarnings('build', d1, m1.saved()).map(w => w.id);
        const alreadyWide = make(); alreadyWide.writablePaths = ['**']; alreadyWide.trust = 'high';
        const savedWide = rules.riskWarnings('access', alreadyWide, alreadyWide).map(w => w.id);

        // confirm gating: no confirm for a safe change, a confirm for a risky one, and "no" blocks
        let asked = 0; let answer = true;
        const ask = async o => { asked++; return answer; };
        const d2 = make(); const m2 = createSettingsModel(d2);
        d2.writablePaths = ['src/**', 'docs/**'];
        const safeOk = await rules.confirmGate('access', d2, m2.saved(), ask);
        const askedSafe = asked;
        d2.trust = 'high';
        answer = false; const declined = await rules.confirmGate('access', d2, m2.saved(), ask);
        answer = true; const accepted = await rules.confirmGate('access', d2, m2.saved(), ask);

        // defaults, detected and reset
        const detected = rules.detectedFrom({ build: { value: 'npm run build', evidence: 'package.json scripts.build' }, test: { value: 'npm test', evidence: 'package.json' },
          baseBranch: { value: 'develop', evidence: 'rules say branch from develop' }, writablePaths: [{ value: 'libs/**', evidence: 'workspace' }, { value: 'apps/**', evidence: 'workspace' }] });
        const buildRule = rules.rulesOf('build')[0];
        const baseRule = rules.rulesOf('general')[0];
        const defaultsNoDetect = { base: rules.defaultText(baseRule, null), build: rules.defaultText(buildRule, null), writable: rules.defaultText(R('writablePaths'), null), risk: rules.defaultText(R('riskPaths'), null) };
        const withDetect = { base: rules.defaultText(baseRule, detected), build: rules.defaultText(buildRule, detected), writable: rules.defaultFor(R('writablePaths'), detected) };
        const badge = { yes: rules.isDetectedValue(buildRule, 'npm run build', detected), no: rules.isDetectedValue(buildRule, 'dotnet build', detected), reason: detected.buildCommand.reason };
        // reset to default: the draft goes back to the default, the section is dirty before and the payload carries the default
        const d3 = make(); const m3 = createSettingsModel(d3);
        const canBefore = rules.canReset(baseRule, d3.baseBranch, null);
        d3.baseBranch = 'feature-x';
        const canAfterEdit = rules.canReset(baseRule, d3.baseBranch, null);
        d3.baseBranch = rules.defaultFor(baseRule, null);
        const resetClean = { dirty: m3.dirtySections(), can: rules.canReset(baseRule, d3.baseBranch, null) };
        const moreLabels = rules.rulesOf('access').filter(r => r.more).map(r => r.label);

        // publisher warning: only local -> remote in Tasks and tracker, and "no" blocks the save
        const t = src => ({ taskSource: src, ado: {} });
        const toRemote = rules.riskWarnings('tasks', t('azure-devops'), t('local')).map(w => w.id);
        const toLocal = rules.riskWarnings('tasks', t('local'), t('azure-devops')).map(w => w.id);
        const sameSource = rules.riskWarnings('tasks', t('local'), t('local')).map(w => w.id);
        let askedPub = 0; const askNo = async o => { askedPub++; return false; };
        const pubBlocked = await rules.confirmGate('tasks', t('azure-devops'), t('local'), askNo);
        const localOk = await rules.confirmGate('tasks', t('local'), t('azure-devops'), askNo);

        // changed values: label, old and new for each changed path only, Pool and project name included
        const before = { baseBranch: 'main', writablePaths: ['src/**'], displayName: 'Old', pool: { concurrency: 1, unattended: false } };
        const after = { baseBranch: 'develop', writablePaths: ['src/**'], displayName: 'New', pool: { concurrency: 3, unattended: false } };
        const names = { baseBranch: 'Base branch', writablePaths: 'Writable paths', displayName: 'Project name', 'pool.concurrency': 'Agents at once', 'pool.unattended': 'Run without a person' };
        const changes = rules.changedValues(['displayName', 'baseBranch', 'writablePaths', 'pool.concurrency', 'pool.unattended'], before, after, p => names[p]);
        const noChanges = rules.changedValues(['baseBranch', 'writablePaths'], before, before, p => names[p]);

        console.log(JSON.stringify({ toRemote, toLocal, sameSource, askedPub, pubBlocked, localOk, changes, noChanges, wide, narrow, none, both, otherSection, savedWide, safeOk, askedSafe, declined, accepted, asked,
          defaultsNoDetect, withDetect, badge, canBefore, canAfterEdit, resetClean, moreLabels, trust: rules.TRUST_DEFAULT }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-settings-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            File.Copy(Wwwroot("js/settingsmodel.js"), Path.Combine(work, "settingsmodel.js"));
            File.Copy(Wwwroot("js/settingsrules.js"), Path.Combine(work, "settingsrules.js"));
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
    public void Wide_patterns_are_recognised_and_narrow_ones_are_not()
    {
        if (RunNode() is not { } r) return;
        Assert.All(r.GetProperty("wide").EnumerateArray(), x => Assert.True(x.GetBoolean()));
        Assert.All(r.GetProperty("narrow").EnumerateArray(), x => Assert.False(x.GetBoolean()));
    }

    [Fact]
    public void Wide_writable_paths_and_trust_high_warn_only_when_newly_turned_on_in_Access_and_safety()
    {
        if (RunNode() is not { } r) return;
        Assert.Empty(Strings(r.GetProperty("none")));
        Assert.Equal(["wide-paths", "trust-high"], Strings(r.GetProperty("both")));
        Assert.Empty(Strings(r.GetProperty("otherSection")));
        Assert.Empty(Strings(r.GetProperty("savedWide")));
    }

    [Fact]
    public void Saving_a_risky_switch_needs_a_confirm_and_no_blocks_the_save()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("safeOk").GetBoolean());
        Assert.Equal(0, r.GetProperty("askedSafe").GetInt32()); // a safe change never asks
        Assert.False(r.GetProperty("declined").GetBoolean());
        Assert.True(r.GetProperty("accepted").GetBoolean());
        Assert.Equal(2, r.GetProperty("asked").GetInt32());
        Assert.Contains("confirm", File.ReadAllText(Wwwroot("js/settings.js")));
        Assert.Contains("await confirmGate(id, draft, model.saved(), ask)", File.ReadAllText(Wwwroot("js/settings.js")));
    }

    [Fact]
    public void Changing_the_publisher_from_local_to_a_remote_warns_that_drafts_leave_this_computer_and_asks_a_confirm()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal(["publisher-remote"], Strings(r.GetProperty("toRemote")));
        Assert.Empty(Strings(r.GetProperty("toLocal")));
        Assert.Empty(Strings(r.GetProperty("sameSource")));
        Assert.False(r.GetProperty("pubBlocked").GetBoolean()); // no is no save
        Assert.Equal(1, r.GetProperty("askedPub").GetInt32()); // only the local-to-remote change asked
        Assert.True(r.GetProperty("localOk").GetBoolean());
    }

    [Fact]
    public void After_a_save_the_list_names_every_changed_value_with_its_label_and_old_and_new_value_and_only_those()
    {
        if (RunNode() is not { } r) return;
        var changes = r.GetProperty("changes").EnumerateArray().Select(c =>
            $"{c.GetProperty("label").GetString()}|{c.GetProperty("old").GetString()}|{c.GetProperty("new").GetString()}").ToArray();
        Assert.Equal(["Project name|Old|New", "Base branch|main|develop", "Agents at once|1|3"], changes);
        Assert.Equal(0, r.GetProperty("noChanges").GetArrayLength());
    }

    [Fact]
    public void Defaults_show_as_hints_and_a_detected_value_becomes_the_default_with_its_reason()
    {
        if (RunNode() is not { } r) return;
        var plain = r.GetProperty("defaultsNoDetect");
        Assert.Equal("Default: main", plain.GetProperty("base").GetString());
        Assert.StartsWith("Default: none", plain.GetProperty("build").GetString());
        Assert.Equal("Default: src/**, tests/**", plain.GetProperty("writable").GetString());
        Assert.Equal("Default: none", plain.GetProperty("risk").GetString());
        var d = r.GetProperty("withDetect");
        Assert.Equal("Default: develop", d.GetProperty("base").GetString());
        Assert.Equal("Default: npm run build", d.GetProperty("build").GetString());
        Assert.Equal(["libs/**", "apps/**"], Strings(d.GetProperty("writable")));
        var badge = r.GetProperty("badge");
        Assert.True(badge.GetProperty("yes").GetBoolean());
        Assert.False(badge.GetProperty("no").GetBoolean());
        Assert.Equal("package.json scripts.build", badge.GetProperty("reason").GetString());
    }

    [Fact]
    public void Reset_to_default_is_offered_only_off_default_and_puts_the_default_back()
    {
        if (RunNode() is not { } r) return;
        Assert.False(r.GetProperty("canBefore").GetBoolean());
        Assert.True(r.GetProperty("canAfterEdit").GetBoolean());
        var clean = r.GetProperty("resetClean");
        Assert.Empty(Strings(clean.GetProperty("dirty")));
        Assert.False(clean.GetProperty("can").GetBoolean());
        Assert.Equal("ask", r.GetProperty("trust").GetString());
        Assert.Equal(["Risk paths", "Test files", "Context documents"], Strings(r.GetProperty("moreLabels")));
    }

    [Fact]
    public void The_page_reuses_the_wizard_fields_and_wires_defaults_reset_detect_and_More_options()
    {
        var settings = File.ReadAllText(Wwwroot("js/settings.js"));
        Assert.Contains("decorate(sectionId, body)", settings);
        Assert.Contains("'Reset to default'", settings);
        Assert.Contains("badge('detected', 'info')", settings);
        Assert.Contains("'More options'", settings);
        Assert.Contains("/wizard/analyze", settings); // detection runs only from the button, not on load
        Assert.DoesNotContain("await post('/wizard/analyze'", settings.Split("async function open(")[1].Split("async function advancedBody")[0]);
    }
}
