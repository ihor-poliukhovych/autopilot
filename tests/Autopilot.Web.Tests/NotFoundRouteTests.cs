using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Unknown addresses show a not-found page instead of quietly showing the Inbox or Projects, and the empty pool's
/// disabled "Run pool" button keeps its visible text as its name, with the hint shown next to it.
/// The pure helpers run in Node (skipped when Node is missing).
/// </summary>
public sealed class NotFoundRouteTests
{
    private const string Script = """
        import { parseRoute, projectPage } from './routes.js';
        import { runPoolButton } from './poolrun.js';
        const tabs = ['inbox', 'tasks', 'pipeline', 'pool', 'knowledge', 'settings', 'runs', 'run', 'needs', 'doctor', 'health', 'foo', 'constructor', '__proto__', 'toString'];
        const hashes = ['', '#', '#/', '#/projects', '#/needs', '#/new', '#/foo', '#/foo/bar', '#/p/my%20key', '#/p/my%20key/doctor', '#/p/k/runs', '#/p/k/run/7', '#/p/k/pipeline/running'];
        console.log(JSON.stringify({
          pages: Object.fromEntries(tabs.map(t => [t, projectPage(t)])),
          routes: Object.fromEntries(hashes.map(x => [x, parseRoute(x)])),
          empty: runPoolButton(0),
          full: runPoolButton(3),
        }));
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
        var work = Path.Combine(Path.GetTempPath(), "autopilot-routes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "routes.js", "poolrun.js" })
                File.Copy(Wwwroot("js/" + name), Path.Combine(work, name));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, WorkingDirectory = work };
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

    private static string Name(JsonElement r, string hash) => r.GetProperty("routes").GetProperty(hash).GetProperty("name").GetString()!;

    [Fact]
    public void Known_tabs_open_their_own_page()
    {
        if (RunNode() is not { } r) return;
        var pages = r.GetProperty("pages");
        foreach (var tab in new[] { "inbox", "tasks", "pipeline", "pool", "knowledge", "settings" })
            Assert.Equal(tab, pages.GetProperty(tab).GetString());
    }

    [Fact]
    public void Legacy_tabs_still_open_their_old_pages()
    {
        if (RunNode() is not { } r) return;
        var pages = r.GetProperty("pages");
        // D-056: the Runs pages are gone; app.js redirects run addresses before it asks for the page.
        Assert.Equal("not-found", pages.GetProperty("runs").GetString());
        Assert.Equal("not-found", pages.GetProperty("run").GetString());
        Assert.Equal("needs", pages.GetProperty("needs").GetString());
        var runs = r.GetProperty("routes").GetProperty("#/p/k/runs");
        Assert.Equal("project", runs.GetProperty("name").GetString());
        Assert.Equal("runs", runs.GetProperty("tab").GetString());
        var detail = r.GetProperty("routes").GetProperty("#/p/k/run/7");
        Assert.Equal("run", detail.GetProperty("tab").GetString());
        Assert.Equal(["7"], detail.GetProperty("rest").EnumerateArray().Select(x => x.GetString()));
        // The run redirect to Pipeline runs before the page decision.
        Assert.Contains("isOldRuns(r.tab)", File.ReadAllText(Wwwroot("js/app.js")));
    }

    [Fact]
    public void Unknown_tabs_are_not_found()
    {
        if (RunNode() is not { } r) return;
        var pages = r.GetProperty("pages");
        foreach (var tab in new[] { "doctor", "health", "foo", "constructor", "__proto__", "toString" })
            Assert.Equal("not-found", pages.GetProperty(tab).GetString());
        var doctor = r.GetProperty("routes").GetProperty("#/p/my%20key/doctor");
        Assert.Equal("project", doctor.GetProperty("name").GetString());
        Assert.Equal("my key", doctor.GetProperty("key").GetString());
        Assert.Equal("doctor", doctor.GetProperty("tab").GetString());
    }

    [Fact]
    public void Project_without_a_tab_opens_the_inbox()
    {
        if (RunNode() is not { } r) return;
        var bare = r.GetProperty("routes").GetProperty("#/p/my%20key");
        Assert.Equal("project", bare.GetProperty("name").GetString());
        Assert.Equal("inbox", bare.GetProperty("tab").GetString());
    }

    [Fact]
    public void Known_top_level_addresses_keep_working_and_unknown_ones_are_not_found()
    {
        if (RunNode() is not { } r) return;
        foreach (var hash in new[] { "", "#", "#/", "#/projects" }) Assert.Equal("projects", Name(r, hash));
        Assert.Equal("needs", Name(r, "#/needs"));
        Assert.Equal("new", Name(r, "#/new"));
        Assert.Equal("not-found", Name(r, "#/foo"));
        Assert.Equal("#/foo", r.GetProperty("routes").GetProperty("#/foo").GetProperty("path").GetString());
        Assert.Equal("not-found", Name(r, "#/foo/bar"));
    }

    [Fact]
    public void Router_draws_not_found_pages_with_links_back()
    {
        var app = File.ReadAllText(Wwwroot("js/app.js"));
        Assert.Contains("parseRoute(location.hash)", app);
        Assert.Contains("projectPage(r.tab) === 'not-found'", app);
        Assert.Contains("notFound(location.hash, `#/p/${encodeURIComponent(r.key)}/inbox`", app);
        Assert.Contains("notFound(r.path, '#/projects', 'Go to Projects')", app);
        Assert.Contains("'Page not found'", app);
        // Unknown tabs no longer fall back to the Inbox.
        Assert.DoesNotContain(": 'inbox');", app);
    }

    [Fact]
    public void Empty_pool_run_button_keeps_its_visible_name_and_describes_the_hint()
    {
        if (RunNode() is not { } r) return;
        var empty = r.GetProperty("empty");
        var attrs = empty.GetProperty("attrs");
        Assert.Equal("Run pool", empty.GetProperty("label").GetString());
        Assert.True(attrs.GetProperty("disabled").GetBoolean());
        Assert.False(attrs.TryGetProperty("title", out _));
        Assert.False(attrs.TryGetProperty("aria-label", out _));
        var hint = empty.GetProperty("hint");
        Assert.Equal("Add tasks to the pool first.", hint.GetProperty("text").GetString());
        Assert.Equal(hint.GetProperty("id").GetString(), attrs.GetProperty("aria-describedby").GetString());

        var full = r.GetProperty("full");
        Assert.False(full.GetProperty("attrs").GetProperty("disabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, full.GetProperty("attrs").GetProperty("aria-describedby").ValueKind);
        Assert.Equal(JsonValueKind.Null, full.GetProperty("hint").ValueKind);
    }

    [Fact]
    public void Pool_page_shows_the_hint_as_visible_text_next_to_the_button()
    {
        var pool = File.ReadAllText(Wwwroot("js/pool.js"));
        // #858: an empty pool shows no disabled Run pool with a hint; its state line's one step is "Pick tasks".
        Assert.Contains("const run = runPoolButton(items.length, status?.pause);", pool);
        Assert.Contains("m.step = { action: 'pick-tasks', label: 'Pick tasks', kind: 'p' };", File.ReadAllText(Wwwroot("js/poolstatus.js")));
        Assert.DoesNotContain("title: items.length ? null : 'Add tasks to the pool first.'", pool);
    }
}
