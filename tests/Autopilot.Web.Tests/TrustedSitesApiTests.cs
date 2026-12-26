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

        await ui.PostAsync(Base + "/tasks/2/answer-and-continue", new { text = "Option B: No, do not open the link to example.com", option = 2, host = "example.com" });
        var sites = new TrustedSiteStore(ui.Workspace, "demo");
        Assert.False(sites.IsTrusted("example.com"));
        Assert.True(sites.IsDeclined("2", "example.com"));
        Assert.False(sites.IsDeclined("1", "example.com"));

        // The routes that only save the answer (task panel, Inbox "answer only") send no option number, only the text.
        await ui.PostAsync(Base + "/tasks/1/answer", new { text = "Option A: Yes, trust example.com and read the link", host = "example.com" });
        Assert.True(sites.IsTrusted("example.com"));
        Assert.Equal(1, Autopilot.Web.TaskOperations.OptionOfAnswer("option b: x") - 1);
    }

    private static async Task<(LocalTaskService Tasks, TrustedSiteStore Sites)> AskAsync(UiFixture ui, string host)
    {
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("first"); // 1
        var item = LocalTaskWorkItemSource.ToItem(tasks.Get(1)!);
        await new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"))
            .SaveAsync(item, LinkTrust.Question(host, new Uri($"https://{host}/spec"), item), CancellationToken.None);
        return (tasks, new TrustedSiteStore(ui.Workspace, "demo"));
    }

    [Fact]
    public async Task After_a_no_for_one_host_the_question_about_another_shows_its_options_and_takes_a_yes()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("first"); // 1
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        var source = new LocalTaskWorkItemSource(tasks, triage);
        async Task<TriageResult> AskTriageAsync(string host)
        {
            var item = LocalTaskWorkItemSource.ToItem(tasks.Get(1)!);
            var question = LinkTrust.Question(host, new Uri($"https://{host}/spec"), item);
            await triage.SaveAsync(item, question, CancellationToken.None);
            await source.RecordTriageAsync(item.Id, question, CancellationToken.None);
            return question;
        }

        var first = await AskTriageAsync("a.example.com");
        await ui.PostAsync(Base + "/tasks/1/answer", new { text = $"Option B: {first.Options![1]}", host = "a.example.com" });
        var second = await AskTriageAsync("b.example.com");

        var (_, waiting) = await ui.GetAsync(Base + "/needs-human");
        var card = Assert.Single(waiting.EnumerateArray());
        Assert.Equal(second.Options, card.GetProperty("options").EnumerateArray().Select(o => o.GetString()!));
        Assert.True(!card.TryGetProperty("askedAgain", out var again) || again.ValueKind == System.Text.Json.JsonValueKind.Null);

        await ui.PostAsync(Base + "/tasks/1/answer", new { text = $"Option A: {second.Options![0]}", host = "b.example.com" });

        var sites = new TrustedSiteStore(ui.Workspace, "demo");
        Assert.Equal(["b.example.com"], sites.List());
        Assert.True(sites.IsDeclined("1", "a.example.com"));
    }

    [Theory]
    [InlineData("answer-and-continue", null)]
    [InlineData("answer-and-continue", "example.com")]
    [InlineData("answer", null)]
    [InlineData("answer", "example.com")]
    public async Task A_yes_for_another_or_no_site_than_the_question_asks_about_is_refused_and_saves_nothing(string route, string? seen)
    {
        await using var ui = new UiFixture();
        var (tasks, sites) = await AskAsync(ui, "other.example.net");

        var (status, problem) = await ui.SendAsync(HttpMethod.Post, $"{Base}/tasks/1/{route}",
            new { text = "Option A: Yes, trust other.example.net and read the link", option = 1, host = seen });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("other.example.net", problem.ToString(), StringComparison.Ordinal);
        Assert.Empty(sites.List());
        Assert.Empty(tasks.Show(1)!.Comments);
    }

    [Theory]
    [InlineData("Option any other than this one is fine")]
    [InlineData("Option a: but do not trust it")]
    [InlineData("Option A")]
    [InlineData("Yes, trust example.com")]
    public async Task A_text_that_is_not_the_exact_option_never_means_yes(string text)
    {
        await using var ui = new UiFixture();
        var (tasks, sites) = await AskAsync(ui, "example.com");

        var (status, _) = await ui.SendAsync(HttpMethod.Post, Base + "/tasks/1/answer", new { text, host = "example.com" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(sites.List());
        Assert.False(sites.IsDeclined("1", "example.com"));
        Assert.Single(tasks.Show(1)!.Comments);
    }
}
