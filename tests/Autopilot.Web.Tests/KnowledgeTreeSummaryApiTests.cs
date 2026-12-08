using System.Text.Json;

namespace Autopilot.Web.Tests;

public sealed class KnowledgeTreeSummaryApiTests
{
    private static IEnumerable<JsonElement> Nodes(JsonElement n)
    {
        yield return n;
        if (n.TryGetProperty("children", out var kids))
        {
            foreach (var k in kids.EnumerateArray())
            {
                foreach (var d in Nodes(k)) yield return d;
            }
        }
    }

    [Fact]
    public async Task The_tree_returns_an_entry_summary_and_null_for_entries_without_one_and_for_folders()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var dir = Path.Combine(ui.RepoFolder, "docs", "knowledge");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "with.md"), "---\ntitle: With\nkind: note\nsummary: Tests fail only under load\n---\nBody\n");
        File.WriteAllText(Path.Combine(dir, "without.md"), "---\ntitle: Without\nkind: note\n---\nBody\n");

        var (_, tree) = await ui.GetAsync("/api/projects/demo/kb/tree");

        var all = tree.GetProperty("roots").EnumerateArray().SelectMany(Nodes).ToList();
        var with = all.Single(n => n.GetProperty("path").GetString()!.EndsWith("with.md") && !n.GetProperty("path").GetString()!.EndsWith("without.md"));
        var without = all.Single(n => n.GetProperty("path").GetString()!.EndsWith("without.md"));
        Assert.Equal("Tests fail only under load", with.GetProperty("summary").GetString());
        Assert.Equal(JsonValueKind.Null, without.GetProperty("summary").ValueKind);
        Assert.All(all.Where(n => n.GetProperty("type").GetString() == "folder"), f => Assert.Equal(JsonValueKind.Null, f.GetProperty("summary").ValueKind));
    }

    [Fact]
    public async Task The_tree_returns_the_updated_date_of_an_entry_and_null_for_no_date_and_for_folders()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var dir = Path.Combine(ui.RepoFolder, "docs", "knowledge");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "dated.md"), "---\ntitle: Dated\nkind: note\nupdated: 2026-12-04\n---\nBody\n");
        File.WriteAllText(Path.Combine(dir, "undated.md"), "---\ntitle: Undated\nkind: note\n---\nBody\n");

        var (_, tree) = await ui.GetAsync("/api/projects/demo/kb/tree");

        var all = tree.GetProperty("roots").EnumerateArray().SelectMany(Nodes).ToList();
        var dated = all.Single(n => n.GetProperty("path").GetString()!.EndsWith("/dated.md"));
        var undated = all.Single(n => n.GetProperty("path").GetString()!.EndsWith("/undated.md"));
        Assert.Equal("2026-12-04", dated.GetProperty("updated").GetString());
        Assert.Equal(JsonValueKind.Null, undated.GetProperty("updated").ValueKind);
        Assert.All(all.Where(n => n.GetProperty("type").GetString() == "folder"), f => Assert.Equal(JsonValueKind.Null, f.GetProperty("updated").ValueKind));
    }

    [Fact]
    public async Task The_tree_returns_updated_and_reviewed_dates_or_null_for_each_entry_and_no_reviewed_for_folders()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var dir = Path.Combine(ui.RepoFolder, "docs", "knowledge");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "both.md"), "---\ntitle: Both\nkind: note\nupdated: 2026-10-01\nreviewed: 2026-11-02\n---\nBody\n");
        File.WriteAllText(Path.Combine(dir, "onlyupdated.md"), "---\ntitle: Only updated\nkind: note\nupdated: 2026-09-15\n---\nBody\n");
        File.WriteAllText(Path.Combine(dir, "neither.md"), "---\ntitle: Neither\nkind: note\n---\nBody\n");

        var (_, tree) = await ui.GetAsync("/api/projects/demo/kb/tree");

        var all = tree.GetProperty("roots").EnumerateArray().SelectMany(Nodes).ToList();
        JsonElement Find(string file) => all.Single(n => n.GetProperty("path").GetString()!.EndsWith("/" + file));
        var both = Find("both.md");
        Assert.Equal("2026-10-01", both.GetProperty("updated").GetString());
        Assert.Equal("2026-11-02", both.GetProperty("reviewed").GetString());
        var only = Find("onlyupdated.md");
        Assert.Equal("2026-09-15", only.GetProperty("updated").GetString());
        Assert.Equal(JsonValueKind.Null, only.GetProperty("reviewed").ValueKind);
        var neither = Find("neither.md");
        Assert.Equal(JsonValueKind.Null, neither.GetProperty("updated").ValueKind);
        Assert.Equal(JsonValueKind.Null, neither.GetProperty("reviewed").ValueKind);
        Assert.All(all.Where(n => n.GetProperty("type").GetString() == "folder"), f => Assert.False(f.TryGetProperty("reviewed", out _)));
    }
}
