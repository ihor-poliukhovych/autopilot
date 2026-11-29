using System.Net;

namespace Autopilot.Web.Tests;

/// <summary>Read endpoints of the knowledge base: tree, entry, unknown path, traversal, missing folder, no writes.</summary>
public sealed class KnowledgeReadApiTests
{
    private const string Base = "/api/projects/demo/kb";

    private static void Write(UiFixture ui, string rel, string text)
    {
        var path = Path.Combine(ui.RepoFolder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string[] Snapshot(UiFixture ui) =>
        [.. Directory.GetFiles(ui.RepoFolder, "*", SearchOption.AllDirectories).Order().Select(f => f + "|" + File.ReadAllText(f))];

    [Fact]
    public async Task Tree_lists_folders_and_entries_with_path_kind_title_and_tags()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "docs/knowledge/a.md", "---\ntitle: Alpha\nkind: rule\ntags: [x, y]\n---\nBody A\n");
        Write(ui, "docs/knowledge/sub/b.md", "# Beta\n\nText\n");

        var (status, body) = await ui.GetAsync($"{Base}/tree");

        Assert.Equal(HttpStatusCode.OK, status);
        var root = body.GetProperty("roots")[0];
        Assert.Equal("folder", root.GetProperty("type").GetString());
        var children = root.GetProperty("children").EnumerateArray().ToList();
        var sub = children.Single(c => c.GetProperty("type").GetString() == "folder");
        Assert.Equal("docs/knowledge/sub", sub.GetProperty("path").GetString());
        Assert.Equal("docs/knowledge/sub/b.md", sub.GetProperty("children")[0].GetProperty("path").GetString());
        var a = children.Single(c => c.GetProperty("type").GetString() == "entry");
        Assert.Equal("docs/knowledge/a.md", a.GetProperty("path").GetString());
        Assert.Equal("Alpha", a.GetProperty("title").GetString());
        Assert.Equal(["x", "y"], a.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.False(string.IsNullOrEmpty(a.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task A_missing_knowledge_folder_gives_an_empty_tree()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.GetAsync($"{Base}/tree");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(body.GetProperty("roots")[0].GetProperty("children").EnumerateArray());
    }

    [Fact]
    public async Task Entry_returns_front_matter_and_markdown_and_changes_no_file()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "docs/knowledge/a.md", "---\ntitle: Alpha\nkind: rule\ntags: [x]\n---\nBody A\n");
        var before = Snapshot(ui);

        var (status, body) = await ui.GetAsync($"{Base}/entry?path=docs/knowledge/a.md");
        await ui.GetAsync($"{Base}/tree");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Alpha", body.GetProperty("title").GetString());
        Assert.Equal(["x"], body.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Contains("Body A", body.GetProperty("markdown").GetString());
        Assert.Equal(before, Snapshot(ui));
    }

    [Fact]
    public async Task Entry_lists_the_entries_it_links_to_and_the_ones_that_link_to_it()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "docs/knowledge/a.md", "---\ntitle: Alpha\nkind: rule\n---\nSee [b](sub/b.md), [gone](missing.md) and [web](https://example.com/x.md).\n");
        Write(ui, "docs/knowledge/sub/b.md", "---\ntitle: Beta\nkind: note\n---\nBack to [a](../a.md).\n");
        Write(ui, "docs/knowledge/c.md", "---\ntitle: Gamma\nkind: note\n---\nAlso [a](a.md).\n");

        var (_, a) = await ui.GetAsync($"{Base}/entry?path=docs/knowledge/a.md");
        var (_, b) = await ui.GetAsync($"{Base}/entry?path=docs/knowledge/sub/b.md");

        Assert.Equal(["docs/knowledge/sub/b.md"], a.GetProperty("linksTo").EnumerateArray().Select(l => l.GetProperty("path").GetString()));
        Assert.Equal("Beta", a.GetProperty("linksTo")[0].GetProperty("title").GetString());
        Assert.Equal(["docs/knowledge/c.md", "docs/knowledge/sub/b.md"], a.GetProperty("linkedFrom").EnumerateArray().Select(l => l.GetProperty("path").GetString()));
        Assert.Equal(["docs/knowledge/a.md"], b.GetProperty("linksTo").EnumerateArray().Select(l => l.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task An_unknown_path_is_404()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.GetAsync($"{Base}/entry?path=docs/knowledge/none.md");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Theory]
    [InlineData("../secret.md")]
    [InlineData("docs/knowledge/../../secret.md")]
    [InlineData("..%2Fsecret.md")]
    [InlineData("secret.md")]
    [InlineData("")]
    public async Task A_path_outside_the_scanned_entries_is_404_and_never_read(string path)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "secret.md", "# Secret\n\nNever served.\n");
        var abs = Path.Combine(Path.GetTempPath(), "kb-outside-" + Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(abs, "# Outside");
        try
        {
            var (status, body) = await ui.GetAsync($"{Base}/entry?path={path}");
            var (absStatus, _) = await ui.GetAsync($"{Base}/entry?path={Uri.EscapeDataString(abs)}");

            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal(HttpStatusCode.NotFound, absStatus);
            Assert.DoesNotContain("Never served", body.ToString());
        }
        finally
        {
            File.Delete(abs);
        }
    }
}
