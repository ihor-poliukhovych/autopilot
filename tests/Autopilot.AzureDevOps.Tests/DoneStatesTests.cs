using Autopilot.Core.Config;

namespace Autopilot.AzureDevOps.Tests;

/// <summary><c>doneStates</c> (ADR 0078): items in a configured done state are not open; nothing is written to the tracker.</summary>
public class DoneStatesTests
{
    private static string Batch(params (int Id, string State)[] items) =>
        "{\"count\":" + items.Length + ",\"value\":[" + string.Join(",", items.Select(i =>
            $"{{\"id\":{i.Id},\"rev\":1,\"fields\":{{\"System.Id\":{i.Id},\"System.Title\":\"Item {i.Id}\",\"System.State\":\"{i.State}\",\"System.Tags\":\"autopilot\"}},\"url\":\"{Ado.Org}/_apis/wit/workItems/{i.Id}\"}}")) + "]}";

    private static FakeHandler Handler(params (int Id, string State)[] items) => new FakeHandler()
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/wiql", Ado.WiqlJson([.. items.Select(i => i.Id)]))
        .On(HttpMethod.Post, $"{Ado.Org}/Shop/_apis/wit/workitemsbatch", Batch(items))
        .On(HttpMethod.Get, $"{Ado.Org}/Shop/_apis/wit/workItems/", "{\"count\":0,\"comments\":[]}");

    /// <summary>Requests that change something in the tracker: everything except the two read endpoints.</summary>
    private static List<RecordedRequest> Writes(FakeHandler handler) => handler.Requests
        .Where(r => r.Method != HttpMethod.Get
            && !(r.Method == HttpMethod.Post
                && (r.Uri.AbsolutePath.EndsWith("/_apis/wit/wiql", StringComparison.Ordinal)
                    || r.Uri.AbsolutePath.EndsWith("/_apis/wit/workitemsbatch", StringComparison.Ordinal))))
        .ToList();

    private static AzureDevOpsSettings Read(string? doneStates) => AzureDevOpsSettings.FromModule(
        doneStates is null
            ? Ado.Module(("organizationUrl", Ado.Org), ("project", Ado.Project))
            : Ado.Module(("organizationUrl", Ado.Org), ("project", Ado.Project), ("doneStates", doneStates)),
        requireRepository: false);

    [Fact]
    public void Without_the_setting_the_built_in_states_are_done()
    {
        var settings = Read(null);

        Assert.Empty(settings.DoneStates);
        Assert.All(new[] { "Closed", "done", " Removed ", "Resolved", "COMPLETED" }, s => Assert.True(settings.IsDoneState(s), s));
        Assert.False(settings.IsDoneState("Active"));
        Assert.False(settings.IsDoneState(null));
        Assert.StartsWith("not set: the built-in states (Closed, Done, Removed, Resolved, Completed)", settings.DoneStatesDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_of_state_names_is_read_trimmed_and_without_repeats()
    {
        var settings = Read("""["Closed", " Removed ", "closed", "Resolved"]""");

        Assert.Equal(["Closed", "Removed", "Resolved"], settings.DoneStates);
        Assert.True(settings.IsDoneState("  resolved "));
        Assert.True(settings.IsDoneState("REMOVED"));
        Assert.False(settings.IsDoneState("Active"));
        Assert.False(settings.IsDoneState(null));
        Assert.Contains("Closed, Removed, Resolved", settings.DoneStatesDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_list_means_the_built_in_states()
    {
        var settings = Read("[]");

        Assert.Empty(settings.DoneStates);
        Assert.True(settings.IsDoneState("Resolved"));
    }

    [Theory]
    [InlineData("Closed; Removed")]
    [InlineData("""["Closed", ""]""")]
    [InlineData("""["Closed", "  "]""")]
    [InlineData("""["Closed", 5]""")]
    [InlineData("""[["Closed"]]""")]
    [InlineData("""{"Closed": true}""")]
    [InlineData("[\"Closed\"")]
    public void A_value_that_is_not_a_list_of_names_is_a_settings_problem(string value)
    {
        var ex = Assert.Throws<AzureDevOpsSettingsException>(() => Read(value));

        var problem = Assert.Single(ex.Problems);
        Assert.StartsWith("\"doneStates\" must be a list of work item state names", problem, StringComparison.Ordinal);
        Assert.Contains(value, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void The_setting_is_read_from_a_list_in_the_project_file_and_written_back_as_a_list()
    {
        var config = ConfigLoader.Parse($$"""
            {
              "modules": {
                "workItems": {
                  "type": "azure-devops",
                  "settings": { "organizationUrl": "{{Ado.Org}}", "project": "Shop", "doneStates": ["Closed", "Removed", "Resolved"] }
                }
              }
            }
            """);

        var settings = AzureDevOpsSettings.FromModule(config.Modules.WorkItems, requireRepository: false);
        var again = ConfigLoader.Parse(ConfigLoader.Serialize(config));

        Assert.Equal(["Closed", "Removed", "Resolved"], settings.DoneStates);
        Assert.Contains("\"doneStates\": [\"Closed\",\"Removed\",\"Resolved\"]", ConfigLoader.Serialize(config), StringComparison.Ordinal);
        Assert.Equal(config.Modules.WorkItems.Settings["doneStates"], again.Modules.WorkItems.Settings["doneStates"]);
    }

    [Fact]
    public async Task Without_the_setting_the_built_in_states_are_left_out_of_the_list()
    {
        var handler = Handler((1, "Active"), (2, "Resolved"), (3, "Closed"), (4, "Duplicate"));
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings());

        var items = await source.ListOpenAsync(default);

        Assert.Equal(["1", "4"], items.Select(i => i.Id));
        Assert.All(items, i => Assert.False(i.Finished));
    }

    [Fact]
    public async Task Items_in_a_done_state_are_not_listed_whatever_the_letter_case()
    {
        var handler = Handler((1, "Active"), (2, "RESOLVED"), (3, " duplicate "), (4, "New"), (5, "Closed"));
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings() with { DoneStates = ["Resolved", "Duplicate", "Closed"] });

        var items = await source.ListOpenAsync(default);

        Assert.Equal(["1", "4"], items.Select(i => i.Id));
        Assert.Empty(Writes(handler));
    }

    [Fact]
    public async Task A_done_item_can_still_be_opened_by_id_and_says_it_is_finished()
    {
        var handler = Handler((2, "Resolved"));
        var source = new AzureDevOpsWorkItemSource(Ado.Client(handler), Ado.Settings() with { DoneStates = ["resolved"] });

        var item = await source.GetAsync("2", default);

        Assert.NotNull(item);
        Assert.Equal("Resolved", item.State);
        Assert.True(item.Finished);
        Assert.Empty(Writes(handler));
    }

    [Fact]
    public async Task Listing_and_opening_with_done_states_only_read_from_the_tracker()
    {
        var handler = Handler((1, "Active"), (2, "Resolved"));
        using var module = AzureDevOpsModule.Create(
            Ado.Module(("organizationUrl", Ado.Org), ("project", Ado.Project), ("doneStates", """["Resolved"]""")),
            Path.GetTempPath(), "main", requireRepository: false,
            options: new AzureDevOpsModuleOptions { Handler = handler, Tokens = new FixedTokenProvider(Ado.Token) });

        var open = await module.WorkItems.ListOpenAsync(default);
        await module.WorkItems.GetAsync("2", default);

        Assert.Equal("1", Assert.Single(open).Id);
        Assert.NotEmpty(handler.Requests);
        Assert.Empty(Writes(handler));
        Assert.All(handler.Requests.Where(r => r.Method != HttpMethod.Get), r => Assert.Equal(HttpMethod.Post, r.Method));
    }
}
