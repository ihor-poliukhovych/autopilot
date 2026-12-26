using System.Net;
using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Net;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>ADR 0275: a person adds and removes trusted sites in Settings, and the Inbox answer to "Do you trust this site?" is the other way in.</summary>
public sealed class TrustedSitesApiTests
{
    private const string Base = "/api/projects/demo";

    [Fact]
    public async Task Settings_lists_adds_and_removes_the_exact_hosts_of_a_project()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (addStatus, added) = await ui.SendAsync(HttpMethod.Post, Base + "/settings/trusted-sites", new { host = "Docs.Example.com" });
        var (badStatus, _) = await ui.SendAsync(HttpMethod.Post, Base + "/settings/trusted-sites", new { host = "https://example.com/path" });
        var (_, listed) = await ui.GetAsync(Base + "/settings/trusted-sites");
        var (removeStatus, removed) = await ui.SendAsync(HttpMethod.Delete, Base + "/settings/trusted-sites/docs.example.com", null);

        Assert.Equal(HttpStatusCode.OK, addStatus);
        Assert.Equal(["docs.example.com"], added.EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        Assert.Single(listed.EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, removeStatus);
        Assert.Empty(removed.EnumerateArray());
    }

    [Fact]
    public async Task Answering_yes_in_the_inbox_trusts_the_host_and_answering_no_only_declines_it_for_that_task()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("first"); // 1
        tasks.Add("second"); // 2
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        foreach (var number in new[] { 1, 2 })
        {
            var item = LocalTaskWorkItemSource.ToItem(tasks.Get(number)!);
            await triage.SaveAsync(item, LinkTrust.Question("example.com", new Uri("https://example.com/spec"), item), CancellationToken.None);
        }

        await ui.PostAsync(Base + "/tasks/2/answer-and-continue", new { text = "Option B: No, do not open the link", option = 2 });
        var sites = new TrustedSiteStore(ui.Workspace, "demo");
        Assert.False(sites.IsTrusted("example.com"));
        Assert.True(sites.IsDeclined("2", "example.com"));
        Assert.False(sites.IsDeclined("1", "example.com"));

        // The routes that only save the answer (task panel, Inbox "answer only") send no option number, only the text.
        await ui.PostAsync(Base + "/tasks/1/answer", new { text = "Option A: Yes, trust example.com" });
        Assert.True(sites.IsTrusted("example.com"));
        Assert.Equal(1, Autopilot.Web.TaskOperations.OptionOfAnswer("option b: x") - 1);
    }
}
