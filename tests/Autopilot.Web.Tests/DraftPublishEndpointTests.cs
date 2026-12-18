using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;

namespace Autopilot.Web.Tests;

/// <summary>Task 1134: the Pool page learns which local drafts wait and publishes them through one endpoint.</summary>
public sealed class DraftPublishEndpointTests
{
    private sealed class Items : IWorkItemSource
    {
        private static readonly WorkItem Item = new("7", "Show where a draft went", "Body.", ["bug"]);

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([Item]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(id == "7" ? Item : null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class CountingPublisher : IPublisher
    {
        public List<PublishRequest> Requests { get; } = [];

        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new PublishResult(true, "https://github.com/acme/widgets/pull/9", null));
        }
    }

    private static Task<ProcessResult> BranchExists(string file, IEnumerable<string> args, string cwd, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? env, CancellationToken ct) =>
        Task.FromResult(new ProcessResult(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero));

    [Fact]
    public async Task The_pool_page_gets_the_waiting_drafts_and_the_button_publishes_them_once()
    {
        var publisher = new CountingPublisher();
        await using var ui = new UiFixture(draftPublishers: (root, config, data, _, _) =>
            new DraftPublishService(root, data, config, publisher, new Items(), BranchExists));
        await ui.CreateProjectAsync("demo");
        var data = ui.Workspace.ProjectFolder("demo");
        var folder = ProjectPaths.RunFolder(ui.RepoFolder, "7", data);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "PULL_REQUEST.md"), "# Show where a draft went\n\nBody.\n");
        File.WriteAllText(Path.Combine(folder, GateReport.FileName), "{\"outcome\":\"Passed\",\"evidence\":{\"reviewVerdict\":\"approve\"}}");

        // The default publisher is local: the page says the draft is not pushed and offers no button.
        var (_, local) = await ui.GetAsync("/api/projects/demo/drafts");
        Assert.False(local.GetProperty("pushes").GetBoolean());
        Assert.Equal(["7"], local.GetProperty("waiting").EnumerateArray().Select(w => w.GetString()));
        var (_, refused) = await ui.PostAsync("/api/projects/demo/drafts/publish");
        Assert.Equal(0, refused.GetProperty("published").GetInt32());
        Assert.Empty(publisher.Requests);

        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Modules = new ModulesConfig { Publisher = new ModuleConfig { Type = "github" } } }, ui.RepoFolder, data);
        var (_, pushing) = await ui.GetAsync("/api/projects/demo/drafts");
        Assert.True(pushing.GetProperty("pushes").GetBoolean());

        var (_, done) = await ui.PostAsync("/api/projects/demo/drafts/publish");
        Assert.Equal(1, done.GetProperty("published").GetInt32());
        var (_, again) = await ui.PostAsync("/api/projects/demo/drafts/publish");

        Assert.Equal(0, again.GetProperty("published").GetInt32());
        Assert.Single(publisher.Requests);
        Assert.Matches(DraftPublishService.TitleRule, publisher.Requests[0].Title!);
        var (_, after) = await ui.GetAsync("/api/projects/demo/drafts");
        Assert.Empty(after.GetProperty("waiting").EnumerateArray());
    }
}
