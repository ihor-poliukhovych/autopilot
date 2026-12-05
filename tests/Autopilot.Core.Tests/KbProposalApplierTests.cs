using Autopilot.Core.Knowledge;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class KbProposalApplierTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 11, 29);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;
    private readonly KbProposalStore _store;

    public KbProposalApplierTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(_repo, "docs", "knowledge"));
        _store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Write(string rel, string text)
    {
        var full = Path.Combine(_repo, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private long Add(KbProposalKind kind, string target, string content, params string[] tasks) =>
        _store.Add(new KbProposal(kind, target, content, tasks.Length == 0 ? ["7"] : tasks))!.Id;

    private KbProposal Accept(long id) => KbProposalApplier.Accept(_store, _repo, id, Today);

    [Fact]
    public void Accept_new_entry_creates_the_file_with_updated_and_sources()
    {
        var id = Add(KbProposalKind.NewEntry, "docs/knowledge/new.md", "---\ntitle: New\nkind: rule\n---\n# New\ntext\n", "7", "8");

        var done = Accept(id);

        var entry = FrontMatter.Parse("x", File.ReadAllText(Path.Combine(_repo, "docs", "knowledge", "new.md")));
        Assert.Equal(Today, entry.Updated);
        Assert.Equal(["7", "8"], entry.Sources);
        Assert.Equal("rule", entry.Kind);
        Assert.Contains("# New\ntext", entry.Body);
        Assert.Equal(KbProposalStatus.Accepted, done.Status);
        Assert.Equal(KbProposalStatus.Accepted, _store.Get(id)!.Status);
    }

    [Fact]
    public void Accept_new_entry_without_front_matter_adds_it()
    {
        var id = Add(KbProposalKind.NewEntry, "docs/knowledge/sub/plain.md", "# Plain\nbody");

        Accept(id);

        var entry = FrontMatter.Parse("x", File.ReadAllText(Path.Combine(_repo, "docs", "knowledge", "sub", "plain.md")));
        Assert.DoesNotContain(entry.Issues, i => i.Severity == KbIssueSeverity.Error);
        Assert.Equal("Plain", entry.Title);
        Assert.Equal(Today, entry.Updated);
    }

    [Fact]
    public void Accept_new_entry_does_not_overwrite_an_existing_file()
    {
        var full = Write("docs/knowledge/a.md", "keep");
        var id = Add(KbProposalKind.NewEntry, "docs/knowledge/a.md", "other");

        Assert.Throws<KbProposalException>(() => Accept(id));

        Assert.Equal("keep", File.ReadAllText(full));
        Assert.Equal(KbProposalStatus.Pending, _store.Get(id)!.Status);
    }

    [Fact]
    public void Accept_change_entry_applies_the_diff_and_sets_updated_and_sources()
    {
        var full = Write("docs/knowledge/a.md", "---\ntitle: A\nupdated: 2020-01-01\nsources: [3]\n---\nline1\nline2\nline3\n");
        var id = Add(KbProposalKind.ChangeEntry, "docs/knowledge/a.md", "--- a/a.md\n+++ b/a.md\n@@ -1,3 +1,3 @@\n line1\n-line2\n+changed\n line3\n", "9");

        Accept(id);

        var entry = FrontMatter.Parse("x", File.ReadAllText(full));
        Assert.Equal("line1\nchanged\nline3\n", entry.Body);
        Assert.Equal(Today, entry.Updated);
        Assert.Equal(["3", "9"], entry.Sources);
        Assert.Equal(KbProposalStatus.Accepted, _store.Get(id)!.Status);
    }

    [Fact]
    public void Accept_change_entry_finds_a_shifted_hunk_and_keeps_crlf()
    {
        var full = Write("docs/knowledge/a.md", "---\r\ntitle: A\r\n---\r\nx\r\ny\r\nz\r\n");
        var id = Add(KbProposalKind.ChangeEntry, "docs/knowledge/a.md", "@@ -1,2 +1,2 @@\n y\n-z\n+w\n");

        Accept(id);

        var text = File.ReadAllText(full);
        Assert.Contains("x\r\ny\r\nw\r\n", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
    }

    [Fact]
    public void Accept_change_entry_that_does_not_apply_leaves_file_and_proposal_unchanged()
    {
        var original = "---\ntitle: A\n---\nline1\nline2\n";
        var full = Write("docs/knowledge/a.md", original);
        var id = Add(KbProposalKind.ChangeEntry, "docs/knowledge/a.md", "@@ -1,2 +1,2 @@\n nope\n-missing\n+x\n");

        var ex = Assert.Throws<KbProposalException>(() => Accept(id));

        Assert.Contains("does not apply", ex.Message);
        Assert.Equal(original, File.ReadAllText(full));
        Assert.Equal(KbProposalStatus.Pending, _store.Get(id)!.Status);
    }

    [Fact]
    public void Accept_change_entry_for_a_missing_file_fails_and_writes_nothing()
    {
        var id = Add(KbProposalKind.ChangeEntry, "docs/knowledge/none.md", "@@ -1 +1 @@\n-a\n+b\n");

        Assert.Throws<KbProposalException>(() => Accept(id));

        Assert.False(File.Exists(Path.Combine(_repo, "docs", "knowledge", "none.md")));
        Assert.Equal(KbProposalStatus.Pending, _store.Get(id)!.Status);
    }

    [Fact]
    public void Accept_mark_stale_keeps_the_body_and_updated_and_adds_sources()
    {
        var full = Write("docs/knowledge/a.md", "---\ntitle: A\nupdated: 2020-01-01\nsources:\n  - 3\n---\nbody text\n");
        var id = Add(KbProposalKind.MarkStale, "docs/knowledge/a.md", "", "4", "3");

        Accept(id);

        var entry = FrontMatter.Parse("x", File.ReadAllText(full));
        Assert.Equal("body text\n", entry.Body);
        Assert.Equal(new DateOnly(2020, 1, 1), entry.Updated);
        Assert.Equal(["3", "4"], entry.Sources);
        Assert.Equal(KbProposalStatus.Accepted, _store.Get(id)!.Status);
    }

    [Fact]
    public void Reject_marks_rejected_keeps_the_record_and_touches_no_file()
    {
        var full = Write("docs/knowledge/a.md", "---\ntitle: A\n---\nbody\n");
        var proposal = new KbProposal(KbProposalKind.ChangeEntry, "docs/knowledge/a.md", "@@ -1 +1 @@\n-a\n+b\n", ["1"]);
        var id = _store.Add(proposal)!.Id;

        KbProposalApplier.Reject(_store, id);

        Assert.Equal(KbProposalStatus.Rejected, _store.Get(id)!.Status);
        Assert.Equal("---\ntitle: A\n---\nbody\n", File.ReadAllText(full));
        Assert.Null(_store.Add(proposal));
    }

    [Fact]
    public void Unknown_and_decided_proposals_are_errors()
    {
        var id = Add(KbProposalKind.MarkStale, "docs/knowledge/a.md", "");
        Write("docs/knowledge/a.md", "---\ntitle: A\n---\nbody\n");
        Accept(id);

        Assert.Contains("no proposal 99", Assert.Throws<KbProposalException>(() => Accept(99)).Message);
        Assert.Contains("not pending", Assert.Throws<KbProposalException>(() => Accept(id)).Message);
        Assert.Contains("not pending", Assert.Throws<KbProposalException>(() => KbProposalApplier.Reject(_store, id)).Message);
        Assert.Contains("no proposal 99", Assert.Throws<KbProposalException>(() => KbProposalApplier.Reject(_store, 99)).Message);
    }

    [Theory]
    [InlineData("docs/knowledge/../../outside.md")]
    [InlineData("../outside.md")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/outside.md")]
    [InlineData(".autopilot/tasks/1.md")]
    [InlineData("docs/other/a.md")]
    [InlineData("docs/knowledge")]
    [InlineData("docs/knowledgebase/a.md")]
    public void Accept_refuses_targets_outside_the_knowledge_base(string target)
    {
        var id = Add(KbProposalKind.NewEntry, target, "# X\ntext");

        Assert.Throws<KbProposalException>(() => Accept(id));

        Assert.Equal(KbProposalStatus.Pending, _store.Get(id)!.Status);
        Assert.False(File.Exists(Path.Combine(_temp, "outside.md")));
        Assert.False(Directory.Exists(Path.Combine(_repo, ".autopilot")));
        Assert.False(Directory.Exists(Path.Combine(_repo, "docs", "other")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_repo, "docs", "knowledge")));
    }

    private const string Doc = "---\ntitle: Mode\n---\n# Mode\n\n## What the pool does\n- one\n- two\n\n## Other\n- three\n";

    [Fact]
    public void ApplyDiff_numbered_header_still_works()
    {
        var diff = "--- a/x.md\n+++ b/x.md\n@@ -7,2 +7,3 @@\n - one\n+- one and a half\n - two\n";
        Assert.Contains("- one\n- one and a half\n- two", KbProposalApplier.ApplyDiff(Doc, diff));
    }

    [Fact]
    public void ApplyDiff_section_name_header_applies_by_content()
    {
        var result = KbProposalApplier.ApplyDiff(Doc, "@@ ## What the pool does\n - two\n+- two and a half\n \n ## Other\n");
        Assert.Contains("- two\n- two and a half\n\n## Other", result);
        var two = KbProposalApplier.ApplyDiff(Doc, "@@ ## A\n - one\n+- x\n@@ ## B\n-- three\n+- four\n");
        Assert.Contains("- x", two);
        Assert.Contains("- four", two);
        Assert.DoesNotContain("- three", two);
    }

    [Fact]
    public void ApplyDiff_ambiguous_or_missing_block_is_refused_with_the_first_old_line()
    {
        var twice = "a\nsame\nb\nsame\n";
        var ambiguous = Assert.Throws<KbProposalException>(() => KbProposalApplier.ApplyDiff(twice, "@@ x\n-same\n+other\n"));
        Assert.Contains("hunk 1", ambiguous.Message);
        Assert.Contains("same", ambiguous.Message);
        var missing = Assert.Throws<KbProposalException>(() => KbProposalApplier.ApplyDiff(twice, "@@ x\n-nothing here\n+y\n"));
        Assert.Contains("hunk 1 does not match the file", missing.Message);
        Assert.Contains("nothing here", missing.Message);
    }

    [Fact]
    public void CannotApplyReason_flags_a_diff_that_does_not_match_and_accept_refuses_a_flagged_proposal()
    {
        Write("docs/knowledge/mode.md", Doc);
        var good = new KbProposal(KbProposalKind.ChangeEntry, "docs/knowledge/mode.md", "@@ ## S\n - one\n+- uno\n", ["7"]);
        Assert.Null(KbProposalApplier.CannotApplyReason(_repo, good));
        var bad = new KbProposal(KbProposalKind.ChangeEntry, "docs/knowledge/mode.md", "@@ ## S\n-- gone\n+- y\n", ["7"]);
        var reason = KbProposalApplier.CannotApplyReason(_repo, bad);
        Assert.NotNull(reason);
        var stored = _store.Add(bad, reason)!;
        Assert.True(stored.NeedsRewrite);
        Assert.True(_store.Get(stored.Id)!.NeedsRewrite);
        var ex = Assert.Throws<KbProposalException>(() => Accept(stored.Id));
        Assert.Contains("needs a rewrite", ex.Message);
        Assert.Equal(KbProposalStatus.Pending, _store.Get(stored.Id)!.Status);
    }

    [Fact]
    public void Accept_new_adr_whose_number_is_taken_gets_the_next_free_number()
    {
        // Proposals made at the same time all pick the next number they saw, so two of them, or one and the base
        // branch, can name the same number.
        Write("docs/adr/0034-existing.md", "# 0034. Existing\n");
        Write("docs/adr/0035-other.md", "# 0035. Other\n");
        var first = Add(KbProposalKind.NewEntry, "docs/adr/0034-new-thing.md", "# 0034. New thing\n\n## Status\n\naccepted\n");
        var second = Add(KbProposalKind.NewEntry, "docs/adr/0034-another-thing.md", "# 0034. Another thing\n");
        Assert.Null(KbProposalApplier.CannotApplyReason(_repo, _store.Get(first)!));

        Accept(first);
        Accept(second);

        var adr = Path.Combine(_repo, "docs", "adr");
        Assert.Equal("# 0034. Existing\n", File.ReadAllText(Path.Combine(adr, "0034-existing.md")));
        Assert.False(File.Exists(Path.Combine(adr, "0034-new-thing.md")));
        Assert.StartsWith("# 0036. New thing\n", File.ReadAllText(Path.Combine(adr, "0036-new-thing.md")));
        Assert.StartsWith("# 0037. Another thing\n", File.ReadAllText(Path.Combine(adr, "0037-another-thing.md")));
    }

    [Fact]
    public void Accept_new_adr_with_a_free_number_keeps_it()
    {
        Write("docs/adr/0001-first.md", "# 0001. First\n");
        var id = Add(KbProposalKind.NewEntry, "docs/adr/0002-second.md", "# 0002. Second\n");

        Accept(id);

        Assert.Equal("# 0002. Second\n", File.ReadAllText(Path.Combine(_repo, "docs", "adr", "0002-second.md")));
    }
}
