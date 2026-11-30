using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class KnowledgeCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kbtest-" + Guid.NewGuid().ToString("N"));

    public KnowledgeCoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Write(string rel, string content)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
    }

    private const string Full = """
        ---
        title: Build rules
        kind: rule
        tags: [build, ci]
        status: active
        updated: 2026-11-01
        reviewed: 2026-11-10
        sources:
          - 12
          - 40
        always: true
        roles: [implementer, reviewer]
        ---
        # Body
        """;

    [Fact]
    public void Scan_returns_tree_of_folders_and_md_entries()
    {
        Write("docs/knowledge/a.md", Full);
        Write("docs/knowledge/sub/b.md", "---\ntitle: B\n---\nx");
        Write("docs/knowledge/sub/ignore.txt", "no");

        var tree = KnowledgeScanner.Scan(_root);

        Assert.Equal(2, tree.Entries.Count);
        var sub = Assert.Single(tree.Root.Children, c => c.IsFolder);
        Assert.Equal("sub", sub.Name);
        Assert.Equal("docs/knowledge/sub/b.md", Assert.Single(sub.Children).Path);
        Assert.Contains(tree.Root.Children, c => !c.IsFolder && c.Path == "docs/knowledge/a.md");
    }

    [Fact]
    public void Scan_honours_custom_kb_path()
    {
        Write("kb/x.md", "---\ntitle: X\n---\n");
        Write("docs/knowledge/y.md", "---\ntitle: Y\n---\n");
        var tree = KnowledgeScanner.Scan(_root, "kb");
        Assert.Equal("kb/x.md", Assert.Single(tree.Entries).Path);
    }

    [Fact]
    public void FrontMatter_parses_all_fields()
    {
        var e = FrontMatter.Parse("a.md", Full);
        Assert.Equal("Build rules", e.Title);
        Assert.Equal("rule", e.Kind);
        Assert.Equal(["build", "ci"], e.Tags);
        Assert.Equal("active", e.Status);
        Assert.Equal(new DateOnly(2026, 11, 1), e.Updated);
        Assert.Equal(new DateOnly(2026, 11, 10), e.Reviewed);
        Assert.Equal(["12", "40"], e.Sources);
        Assert.True(e.Always);
        Assert.Equal(["implementer", "reviewer"], e.Roles);
        Assert.True(e.IsValid);
        Assert.Empty(e.Issues);
    }

    [Fact]
    public void FrontMatter_title_may_contain_commas()
    {
        var e = FrontMatter.Parse("a.md", "---\ntitle: \"Hello, world\"\n---\n");
        Assert.Equal("Hello, world", e.Title);
    }

    [Fact]
    public void Validation_reports_unknown_kind_missing_title_and_bad_dates_without_throwing()
    {
        var e = FrontMatter.Parse("a.md",
            "---\nkind: banana\nupdated: yesterday\nreviewed: 2026-13-40\nalways: maybe\n---\nbody");

        Assert.False(e.IsValid);
        var msgs = e.Issues.Where(i => i.Severity == KbIssueSeverity.Error).Select(i => i.Message).ToList();
        Assert.Contains(msgs, m => m.Contains("Unknown kind 'banana'") && m.Contains("adr, rule, skill, glossary, context, feature, epic, note"));
        Assert.Contains(msgs, m => m.Contains("Missing title"));
        Assert.Contains(msgs, m => m.Contains("Bad date for updated"));
        Assert.Contains(msgs, m => m.Contains("Bad date for reviewed"));
        Assert.Contains(msgs, m => m.Contains("always"));
        Assert.Null(e.Updated);
    }

    [Fact]
    public void Unclosed_front_matter_does_not_throw()
    {
        var e = FrontMatter.Parse("a.md", "---\ntitle: X\nno end");
        Assert.Contains(e.Issues, i => i.Message.Contains("not closed"));
    }

    [Fact]
    public void Adr_folder_is_read_as_kind_adr_without_moving()
    {
        Write("docs/adr/0001-x.md", "---\ntitle: Use X\nkind: note\n---\n");
        Write("docs/adr/0002-y.md", "# Y decision\n");

        var tree = KnowledgeScanner.Scan(_root);

        Assert.All(tree.Entries, e => Assert.Equal("adr", e.Kind));
        Assert.Equal(2, tree.Entries.Count);
        Assert.NotNull(tree.AdrRoot);
        Assert.True(File.Exists(Path.Combine(_root, "docs", "adr", "0001-x.md")));
        Assert.Contains(tree.Entries, e => e.Path == "docs/adr/0001-x.md");
    }

    [Fact]
    public void Entry_without_front_matter_loads_with_defaults_and_warning()
    {
        Write("docs/knowledge/plain.md", "# Plain heading\n\ntext");
        var e = Assert.Single(KnowledgeScanner.Scan(_root).Entries);

        Assert.False(e.HasFrontMatter);
        Assert.Equal("Plain heading", e.Title);
        Assert.Equal("note", e.Kind);
        Assert.False(e.Always);
        Assert.Empty(e.Tags);
        Assert.Contains(e.Issues, i => i.Severity == KbIssueSeverity.Warning);
        Assert.True(e.IsValid);
    }

    [Fact]
    public void LinkGraph_returns_entries_that_link_to_an_entry()
    {
        Write("docs/knowledge/target.md", "---\ntitle: T\n---\n");
        Write("docs/knowledge/a.md", "---\ntitle: A\n---\nsee [t](target.md) and [web](https://x.io/target.md)");
        Write("docs/knowledge/sub/b.md", "---\ntitle: B\n---\nsee [t](../target.md#part)");
        Write("docs/knowledge/c.md", "---\ntitle: C\n---\nno links, [other](missing.md)");

        var tree = KnowledgeScanner.Scan(_root);
        var links = new KnowledgeLinks(tree.Entries);

        Assert.Equal(["docs/knowledge/a.md", "docs/knowledge/sub/b.md"],
            links.LinkedFrom("docs/knowledge/target.md"));
        Assert.Empty(links.LinkedFrom("docs/knowledge/c.md"));
    }

    [Fact]
    public void Freshness_reviewed_when_review_is_not_older_than_update()
    {
        var e = FrontMatter.Parse("a.md", Full);
        var f = KnowledgeFreshness.Evaluate(e, new DateOnly(2027, 6, 1));
        Assert.Equal(FreshnessState.Reviewed, f.State);
        Assert.Equal("reviewed on 2026-11-10", f.Describe());
    }

    [Fact]
    public void Freshness_may_be_stale_since_last_source_task()
    {
        var e = FrontMatter.Parse("a.md", "---\ntitle: A\nupdated: 2026-01-01\nsources: [3, 9]\n---\n");
        var f = KnowledgeFreshness.Evaluate(e, new DateOnly(2026, 11, 28));
        Assert.Equal(FreshnessState.MayBeStale, f.State);
        Assert.Equal("9", f.SinceTask);
        Assert.Equal("may be stale since task 9", f.Describe());
    }

    [Fact]
    public void Freshness_stale_when_review_older_than_update_and_update_is_old()
    {
        var e = FrontMatter.Parse("a.md", "---\ntitle: A\nupdated: 2026-03-01\nreviewed: 2026-02-01\n---\n");
        Assert.Equal(FreshnessState.MayBeStale, KnowledgeFreshness.Evaluate(e, new DateOnly(2026, 11, 28)).State);
    }

    [Fact]
    public void Freshness_fresh_when_recently_updated()
    {
        var e = FrontMatter.Parse("a.md", "---\ntitle: A\nupdated: 2026-11-20\nsources: [5]\n---\n");
        Assert.Equal(FreshnessState.Fresh, KnowledgeFreshness.Evaluate(e, new DateOnly(2026, 11, 28)).State);
    }

    [Fact]
    public void Scan_does_not_read_outside_the_knowledge_folder()
    {
        Write("outside.md", "---\ntitle: Out\n---\n");
        Write("docs/knowledge/in.md", "---\ntitle: In\n---\n");

        Assert.Equal("docs/knowledge/in.md", Assert.Single(KnowledgeScanner.Scan(_root).Entries).Path);
        Assert.Empty(KnowledgeScanner.Scan(_root, "../escape").Entries);
        Assert.Empty(KnowledgeScanner.Scan(_root, Path.GetTempPath()).Entries);
    }

    [Fact]
    public void Scan_skips_symlinked_files_and_folders()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.md"), "---\ntitle: Secret\n---\n");
        Write("docs/knowledge/real.md", "---\ntitle: Real\n---\n");

        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "docs", "knowledge", "linkdir"), outside);
            File.CreateSymbolicLink(Path.Combine(_root, "docs", "knowledge", "linkfile.md"),
                Path.Combine(outside, "secret.md"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // symlinks not permitted on this machine
        }

        var tree = KnowledgeScanner.Scan(_root);
        Assert.Equal("docs/knowledge/real.md", Assert.Single(tree.Entries).Path);
    }
}
