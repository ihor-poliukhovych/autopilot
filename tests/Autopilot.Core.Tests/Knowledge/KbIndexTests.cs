using Autopilot.Core.Knowledge;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class KbIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kbidx-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_root, "out", "kb-index.db");

    public KbIndexTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Write(string rel, string content)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    [Fact]
    public void Chunks_split_at_headings_and_ignore_fenced_hashes()
    {
        var chunks = KbIndex.Chunk("T", "intro\n# One\nalpha\n```\n# not a heading\n```\n## Two\nbeta");
        Assert.Equal(["T", "One", "Two"], chunks.Select(c => c.Heading).ToArray());
        Assert.Contains("# not a heading", chunks[1].Text);
        Assert.All(chunks, c => Assert.True(c.Tokens > 0));
    }

    [Fact]
    public void Build_stores_path_kind_tags_and_tokens_per_chunk()
    {
        Write("docs/knowledge/a.md", "---\ntitle: A\nkind: rule\ntags: [build]\n---\n# One\nwidgets here\n# Two\ngadgets here");
        var result = KbIndex.Build(_root, Db);
        Assert.Equal(new KbIndexResult(1, 0, 0), result);
        var hits = KbIndex.Search(Db, "widgets");
        var hit = Assert.Single(hits);
        Assert.Equal("docs/knowledge/a.md", hit.Path);
        Assert.Equal("rule", hit.Kind);
        Assert.Equal(["build"], hit.Tags);
        Assert.Equal("One", hit.Heading);
        Assert.True(hit.Tokens > 0);
        Assert.Contains("[widgets]", hit.Snippet);
    }

    [Fact]
    public void Unchanged_file_is_not_reindexed_changed_is_and_deleted_is_removed()
    {
        Write("docs/knowledge/a.md", "# A\nwidgets");
        Write("docs/knowledge/b.md", "# B\ngadgets");
        Assert.Equal(new KbIndexResult(2, 0, 0), KbIndex.Build(_root, Db));
        Assert.Equal(new KbIndexResult(0, 2, 0), KbIndex.Build(_root, Db));

        Write("docs/knowledge/a.md", "# A\nsprockets");
        File.Delete(Path.Combine(_root, "docs/knowledge/b.md"));
        Assert.Equal(new KbIndexResult(1, 0, 1), KbIndex.Build(_root, Db));
        Assert.Empty(KbIndex.Search(Db, "widgets"));
        Assert.Empty(KbIndex.Search(Db, "gadgets"));
        Assert.Single(KbIndex.Search(Db, "sprockets"));

        Assert.Equal(new KbIndexResult(1, 0, 0), KbIndex.Build(_root, Db, force: true));
    }

    [Fact]
    public void Chunk_with_more_query_matches_ranks_higher()
    {
        Write("docs/knowledge/one.md", "# One\ncaching only");
        Write("docs/knowledge/two.md", "# Two\ncaching and retries together");
        KbIndex.Build(_root, Db);
        var hits = KbIndex.Search(Db, "caching retries");
        Assert.Equal(["docs/knowledge/two.md", "docs/knowledge/one.md"], hits.Select(h => h.Path).ToArray());
    }

    [Fact]
    public void Kind_tag_and_limit_filter_results()
    {
        Write("docs/knowledge/a.md", "---\nkind: rule\ntags: [x]\n---\n# A\nshared term");
        Write("docs/knowledge/b.md", "---\nkind: note\ntags: [y]\n---\n# B\nshared term");
        Write("docs/knowledge/c.md", "---\nkind: note\ntags: [y]\n---\n# C\nshared term");
        KbIndex.Build(_root, Db);
        Assert.Equal(["docs/knowledge/a.md"], KbIndex.Search(Db, "shared", kind: "rule").Select(h => h.Path).ToArray());
        Assert.Equal(2, KbIndex.Search(Db, "shared", tag: "y").Count);
        Assert.Single(KbIndex.Search(Db, "shared", limit: 1));
        Assert.Empty(KbIndex.Search(Db, "\"* ("));
    }
}
