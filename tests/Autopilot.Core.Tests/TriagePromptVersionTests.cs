using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Tests;

public sealed class TriagePromptVersionTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static readonly WorkItem Item = new("7", "Title", "Body", []);
    private static readonly TriageResult Verdict = new(TriageLabel.NeedsHuman, "unclear", [], RiskLevel.Low);

    [Fact]
    public void The_version_is_stable_and_short()
    {
        Assert.Equal(TriagePromptVersion.Current, TriagePromptVersion.Current);
        Assert.Equal(12, TriagePromptVersion.Current.Length);
    }

    [Fact]
    public async Task A_saved_verdict_carries_the_current_version_and_is_not_stale()
    {
        var store = new TriageStore(_temp);
        await store.SaveAsync(Item, Verdict, CancellationToken.None);
        var record = await store.LoadRecordAsync("7", CancellationToken.None);
        Assert.Equal(TriagePromptVersion.Current, record!.PromptVersion);
        var summary = await WorkItemListService.SummarizeAsync(store, Item, CancellationToken.None);
        Assert.False(summary!.Stale);
        Assert.False(summary.RulesChanged);
    }

    [Fact]
    public async Task A_verdict_from_older_rules_is_stale_even_when_the_text_is_unchanged()
    {
        var store = new TriageStore(_temp);
        await store.SaveAsync(Item, Verdict, CancellationToken.None);
        // The same record with another version, as if the triage rules changed since.
        var old = (await store.LoadRecordAsync("7", CancellationToken.None))! with { PromptVersion = "000000000000" };
        await File.WriteAllTextAsync(store.JsonPath("7"), JsonSerializer.Serialize(old, ConfigLoader.JsonOptions));
        var summary = await WorkItemListService.SummarizeAsync(store, Item, CancellationToken.None);
        Assert.True(summary!.Stale);
        Assert.True(summary.RulesChanged);
    }

    [Fact]
    public async Task A_verdict_from_before_versions_existed_is_stale()
    {
        var store = new TriageStore(_temp);
        await store.SaveAsync(Item, Verdict, CancellationToken.None);
        var old = (await store.LoadRecordAsync("7", CancellationToken.None))! with { PromptVersion = null };
        await File.WriteAllTextAsync(store.JsonPath("7"), JsonSerializer.Serialize(old, ConfigLoader.JsonOptions));
        Assert.True((await WorkItemListService.SummarizeAsync(store, Item, CancellationToken.None))!.RulesChanged);
    }

    [Fact]
    public async Task A_changed_text_is_stale_but_not_a_rules_change()
    {
        var store = new TriageStore(_temp);
        await store.SaveAsync(Item, Verdict, CancellationToken.None);
        var summary = await WorkItemListService.SummarizeAsync(store, Item with { Body = "Other" }, CancellationToken.None);
        Assert.True(summary!.Stale);
        Assert.False(summary.RulesChanged);
    }
}
