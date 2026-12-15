using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Search across all settings (settingssearch.js, run in Node; skipped when Node is missing) and the phone and theme rules of the page.</summary>
public sealed class SettingsSearchTests
{
    private const string Script = """
        const { SECTIONS } = await import('./settingsmodel.js');
        const { POOL_FIELDS } = await import('./settingspool.js');
        const { buildIndex, search } = await import('./settingssearch.js');
        const draft = { repositoryFolder: 'x', key: 'k', baseBranch: 'main', branchTemplate: 'a/{id}', naming: { x: 1 }, repoAssets: {} };
        const index = buildIndex(draft);
        // every key: the path itself, as typed, must find an entry in the section that owns it
        const keys = [];
        for (const s of SECTIONS) for (const p of s.fields) keys.push({ id: p, section: s.id });
        for (const f of POOL_FIELDS) keys.push({ id: 'pool.' + f.key, section: 'pool' });
        keys.push({ id: 'branchTemplate', section: 'advanced' }, { id: 'naming', section: 'advanced' });
        const missing = keys.filter(k => !search(index, k.id).some(e => e.id === k.id && e.section === k.section)).map(k => k.id);
        // the plain label finds it too
        const byLabel = keys.filter(k => { const e = index.find(x => x.id === k.id); return !search(index, e.label).some(x => x.id === k.id); }).map(k => k.id);
        const base = search(index, 'base branch')[0];
        const agents = search(index, 'agents at once')[0];
        const signIn = ['login', 'sign in', 'account', 'claude'].map(q => search(index, q).some(e => e.section === 'signin'));
        const trustShown = search(buildIndex(draft), 'trust level').some(e => e.id === 'trust');
        const trustHidden = search(buildIndex(draft, new Set(['trust'])), 'trust level').some(e => e.id === 'trust');
        console.log(JSON.stringify({ trustShown, trustHidden, signIn, missing, byLabel, count: keys.length, base: base.section, agents: agents.section, none: search(index, 'zzzz').length, empty: search(index, '').length }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-settings-search-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var f in new[] { "settingsmodel.js", "settingspool.js", "settingssearch.js" })
                File.Copy(Wwwroot("js/" + f), Path.Combine(work, f));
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

    [Fact]
    public void Every_setting_key_is_reachable_by_search()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("count").GetInt32() > 40);
        Assert.Empty(r.GetProperty("missing").EnumerateArray());
        Assert.Empty(r.GetProperty("byLabel").EnumerateArray());
        Assert.All(r.GetProperty("signIn").EnumerateArray(), x => Assert.True(x.GetBoolean())); // login, sign in, account, claude
        Assert.Equal("general", r.GetProperty("base").GetString());
        Assert.Equal("pool", r.GetProperty("agents").GetString());
        Assert.Equal(0, r.GetProperty("none").GetInt32());
        Assert.Equal(0, r.GetProperty("empty").GetInt32());
    }

    [Fact]
    public void A_planned_setting_is_left_out_of_the_search()
    {
        if (RunNode() is not { } r) return;
        Assert.True(r.GetProperty("trustShown").GetBoolean());
        Assert.False(r.GetProperty("trustHidden").GetBoolean());
    }

    [Fact]
    public void The_page_has_a_search_box_that_opens_the_section_and_the_css_handles_phone_and_both_themes()
    {
        var js = File.ReadAllText(Wwwroot("js/settings.js"));
        Assert.Contains("settingssearch.js", js);
        Assert.Contains("type: 'search'", js);
        Assert.Contains("await open(entry.section)", js);
        var css = File.ReadAllText(Wwwroot("app.css"));
        var block = string.Join('\n', css.Split('\n').Where(l => l.Contains(".settings-page .set-result") || l.Contains(".settings-page .set-search") || l.Contains(".settings-page .set-found")));
        Assert.Contains("min-height: 44px", block); // phone touch target
        Assert.DoesNotContain("#", block); // colours come from the theme tokens, so light and dark both work
    }
}
