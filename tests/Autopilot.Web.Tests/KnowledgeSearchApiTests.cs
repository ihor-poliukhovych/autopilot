using System.Net;

namespace Autopilot.Web.Tests;

/// <summary>GET /kb/search: ranked results with snippets, one per entry, fresh after a change, and bad input is a 400.</summary>
public sealed class KnowledgeSearchApiTests
{
    private const string Base = "/api/projects/demo/kb";

    private static void Write(UiFixture ui, string rel, string text)
    {
        var path = Path.Combine(ui.RepoFolder, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public async Task Search_returns_ranked_entries_with_title_kind_heading_and_a_marked_snippet()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "docs/knowledge/deploy.md", "---\ntitle: Deploy steps\nkind: rule\ntags: [ops]\n---\n## Release\n\nRun the release script, then check the release notes.\n\n## Rollback\n\nRelease the previous build.\n");
        Write(ui, "docs/knowledge/words.md", "---\ntitle: Words\nkind: glossary\n---\nA release is a build that people use.\n");
        Write(ui, "docs/knowledge/other.md", "---\ntitle: Other\nkind: note\n---\nNothing to see.\n");

        var (status, body) = await ui.GetAsync($"{Base}/search?q=release");

        Assert.Equal(HttpStatusCode.OK, status);
        var results = body.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["docs/knowledge/deploy.md", "docs/knowledge/words.md"], results.Select(r => r.GetProperty("path").GetString()).Order());
        var deploy = results.Single(r => r.GetProperty("path").GetString() == "docs/knowledge/deploy.md");
        Assert.Equal("Deploy steps", deploy.GetProperty("title").GetString());
        Assert.Equal("rule", deploy.GetProperty("kind").GetString());
        Assert.Equal(["ops"], deploy.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        var segments = deploy.GetProperty("snippet").EnumerateArray().ToList();
        Assert.Contains(segments, s => s.GetProperty("match").GetBoolean() && string.Equals(s.GetProperty("text").GetString(), "release", StringComparison.OrdinalIgnoreCase));
        Assert.All(segments, s => Assert.DoesNotContain('\u0002', s.GetProperty("text").GetString() ?? ""));
        Assert.False(string.IsNullOrEmpty(deploy.GetProperty("heading").GetString()));
        Assert.True(deploy.GetProperty("matches").GetInt32() >= 1);
    }

    [Fact]
    public async Task Markdown_link_brackets_in_a_snippet_are_not_taken_for_matches()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "docs/knowledge/a.md", "---\ntitle: Alpha\nkind: rule\n---\nSee the [guide](b.md) about bananas.\n");

        var (_, body) = await ui.GetAsync($"{Base}/search?q=bananas");

        var segments = body.GetProperty("results")[0].GetProperty("snippet").EnumerateArray().ToList();
        Assert.Equal(["bananas"], segments.Where(s => s.GetProperty("match").GetBoolean()).Select(s => s.GetProperty("text").GetString()));
        Assert.Contains("[guide](b.md)", string.Concat(segments.Select(s => s.GetProperty("text").GetString())));
    }

    [Fact]
    public async Task Search_sees_a_changed_file_and_can_filter_by_kind()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "docs/knowledge/a.md", "---\ntitle: Alpha\nkind: rule\n---\nAbout apples.\n");
        Write(ui, "docs/knowledge/b.md", "---\ntitle: Beta\nkind: note\n---\nAbout apples too.\n");

        var (_, first) = await ui.GetAsync($"{Base}/search?q=pears");
        Write(ui, "docs/knowledge/a.md", "---\ntitle: Alpha\nkind: rule\n---\nAbout pears now.\n");
        var (_, second) = await ui.GetAsync($"{Base}/search?q=pears");
        var (_, rules) = await ui.GetAsync($"{Base}/search?q=apples&kind=note");

        Assert.Empty(first.GetProperty("results").EnumerateArray());
        Assert.Equal(["docs/knowledge/a.md"], second.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("path").GetString()));
        Assert.Equal(["docs/knowledge/b.md"], rules.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("path").GetString()));
    }

    [Fact]
    public async Task An_empty_query_gives_no_results_and_writes_nothing_into_the_repository()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Write(ui, "docs/knowledge/a.md", "---\ntitle: Alpha\nkind: rule\n---\nText.\n");
        var before = Directory.GetFiles(ui.RepoFolder, "*", SearchOption.AllDirectories).Order().ToArray();

        var (status, body) = await ui.GetAsync($"{Base}/search?q=%20");
        await ui.GetAsync($"{Base}/search?q=text");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(body.GetProperty("results").EnumerateArray());
        Assert.Equal(before, Directory.GetFiles(ui.RepoFolder, "*", SearchOption.AllDirectories).Order().ToArray());
    }

    [Theory]
    [InlineData("q=x&kind=bogus")]
    public async Task An_unknown_kind_is_400(string query)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.GetAsync($"{Base}/search?{query}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task A_very_long_query_is_400()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, _) = await ui.GetAsync($"{Base}/search?q={new string('a', 201)}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }
}
