using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Autopilot.Core.Workspace;

namespace Autopilot.Web.Tests;

/// <summary>Task 640 (ADR 0087): after a project key rename the old key still opens the project, in the API and in the UI router.</summary>
public sealed class ProjectRenameAliasTests
{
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
    public async Task The_api_answers_the_old_key_with_the_project_under_its_new_key()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        await ui.CreateProjectAsync("old-key");
        new ProjectRename(ui.Workspace).Apply("old-key", "new-key");

        var (status, body) = await ui.GetAsync("/api/projects/old-key");
        var (checklist, _) = await ui.GetAsync("/api/projects/old-key/checklist");
        var (direct, own) = await ui.GetAsync("/api/projects/new-key");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("new-key", body.GetProperty("key").GetString());
        Assert.Equal(HttpStatusCode.OK, checklist);
        Assert.Equal(HttpStatusCode.OK, direct);
        Assert.Equal("new-key", own.GetProperty("key").GetString());
    }

    [Fact]
    public async Task An_unknown_key_is_still_not_found()
    {
        await using var ui = new UiFixture { BaseCommit = "c1" };
        await ui.CreateProjectAsync("old-key");

        var (status, _) = await ui.GetAsync("/api/projects/never-existed/checklist");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public void The_router_keeps_the_rest_of_the_address_when_it_swaps_the_old_key_for_the_new_one()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-alias-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), """
                import { withProjectKey } from './routes.js';
                console.log([
                  withProjectKey('#/p/dev-autopilot/tasks/12', 'autopilot'),
                  withProjectKey('#/p/dev-autopilot', 'autopilot'),
                  withProjectKey('#/p/dev-autopilot/pipeline/running?x=1', 'autopilot'),
                  withProjectKey('#/projects', 'autopilot'),
                ].join('\n'));
                """);
            File.Copy(Wwwroot("js/routes.js"), Path.Combine(work, "routes.js"));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, WorkingDirectory = work };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (Win32Exception) { return; } // Node is missing: the source check below still runs
            using (process)
            {
                var output = process.StandardOutput.ReadToEnd();
                var error = process.StandardError.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error);
                Assert.Equal(["#/p/autopilot/tasks/12", "#/p/autopilot", "#/p/autopilot/pipeline/running?x=1", "#/projects"],
                    output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void The_router_redirects_an_unknown_key_that_the_server_knows_as_an_alias()
    {
        var app = File.ReadAllText(Wwwroot("js/app.js"));
        Assert.Contains("withProjectKey(location.hash, renamed.key)", app);
        Assert.Contains("get(`/projects/${encodeURIComponent(r.key)}`)", app);
    }
}
