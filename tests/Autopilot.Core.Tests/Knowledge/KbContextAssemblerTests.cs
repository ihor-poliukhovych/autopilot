using Autopilot.Core.Knowledge;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class KbContextAssemblerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kbctx-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_root, "out", "kb-index.db");

    public KbContextAssemblerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private static KbEntry Entry(string path, string body, bool always = false, params string[] roles) =>
        new() { Path = path, Title = path, Kind = "note", Body = body, Always = always, Roles = roles };

    private void Index(params KbEntry[] entries)
    {
        foreach (var e in entries)
        {
            var p = Path.Combine(_root, e.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, "# " + e.Title + "\n" + e.Body);
        }

        KbIndex.Build(_root, Db);
    }

    private static string Words(string word, int tokens) => string.Join(" ", Enumerable.Repeat(word, tokens * 4 / (word.Length + 1)));

    [Fact]
    public void Always_entries_filter_by_role_and_come_before_hits()
    {
        var hit = Entry("docs/knowledge/hit.md", "widgets are great");
        var any = Entry("docs/knowledge/any.md", "rule for all", true);
        var dev = Entry("docs/knowledge/dev.md", "rule for dev", true, "implementer");
        var rev = Entry("docs/knowledge/rev.md", "rule for reviewer", true, "reviewer");
        Index(hit, any, dev, rev);

        var r = KbContextAssembler.Assemble([hit, any, dev, rev], Db, "implementer", "widgets");
        Assert.Equal(["docs/knowledge/any.md", "docs/knowledge/dev.md", "docs/knowledge/hit.md"], r.Paths);
        Assert.Equal([true, true, false], r.Items.Select(i => i.Always).ToArray());
        Assert.All(r.Items, i => Assert.True(i.Tokens > 0));
    }

    [Fact]
    public void Entry_is_not_added_twice_when_always_and_hit()
    {
        var a = Entry("docs/knowledge/a.md", "widgets rule", true);
        var b = Entry("docs/knowledge/b.md", "widgets note");
        Index(a, b);
        var r = KbContextAssembler.Assemble([a, b], Db, "x", "widgets");
        Assert.Equal(2, r.Paths.Count);
        Assert.Equal(2, r.Paths.Distinct().Count());
    }

    [Fact]
    public void Total_tokens_never_exceed_budget_and_large_items_are_skipped()
    {
        var big = Entry("docs/knowledge/big.md", "widgets " + Words("pad", 500), true);
        var small = Entry("docs/knowledge/small.md", "widgets small");
        Index(big, small);

        var r = KbContextAssembler.Assemble([big, small], Db, "x", "widgets", 100);
        Assert.Equal(["docs/knowledge/small.md"], r.Paths);
        Assert.True(r.TotalTokens <= 100);

        var all = KbContextAssembler.Assemble([big, small], Db, "x", "widgets");
        Assert.Equal(2, all.Paths.Count);
        Assert.True(all.TotalTokens <= KbContextAssembler.DefaultTokenBudget);
    }

    [Fact]
    public void Zero_budget_returns_empty()
    {
        var a = Entry("docs/knowledge/a.md", "widgets", true);
        Index(a);
        Assert.Empty(KbContextAssembler.Assemble([a], Db, "x", "widgets", 0).Items);
    }

    [Fact]
    public void Empty_query_returns_only_always_entries()
    {
        var a = Entry("docs/knowledge/a.md", "widgets", true);
        var b = Entry("docs/knowledge/b.md", "widgets too");
        Index(a, b);
        Assert.Equal(["docs/knowledge/a.md"], KbContextAssembler.Assemble([a, b], Db, "x", "  ").Paths);
        Assert.Equal(["docs/knowledge/a.md"], KbContextAssembler.Assemble([a, b], Db, "x", "").Paths);
    }
}
