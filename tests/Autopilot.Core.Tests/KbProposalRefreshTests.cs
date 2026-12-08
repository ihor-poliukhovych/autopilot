using Autopilot.Core.Knowledge;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 835: the three-way merge of a stale proposal, the stored revision and the keeper stats.</summary>
public sealed class KbProposalRefreshTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly KbProposalStore _store;

    public KbProposalRefreshTests() => _store = new KbProposalStore(new Ws(Path.Combine(_temp, "ws")), "demo");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private const string Base = "# T\n\none\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\n";
    private const string Diff = "@@ -3,1 +3,1 @@\n-one\n+ONE\n";

    [Fact]
    public void Other_lines_changed_in_the_file_merge_cleanly_and_the_new_diff_applies_to_the_current_file()
    {
        var ours = Base.Replace("ten", "TEN", StringComparison.Ordinal).Replace("# T", "# Title", StringComparison.Ordinal);

        var result = Assert.IsType<KbRefreshResult.Merged>(KbProposalRefresher.Merge(Base, ours, Diff));

        Assert.Equal(ours.Replace("one", "ONE", StringComparison.Ordinal), result.Text);
        var diff = KbProposalRefresher.UnifiedDiff(ours, result.Text);
        Assert.Equal(result.Text, KbProposalApplier.ApplyDiff(ours, diff));
    }

    [Fact]
    public void Overlapping_edits_of_the_same_lines_are_a_conflict()
    {
        var ours = Base.Replace("one", "uno", StringComparison.Ordinal);

        Assert.IsType<KbRefreshResult.Conflict>(KbProposalRefresher.Merge(Base, ours, Diff));
    }

    [Fact]
    public void A_diff_that_does_not_apply_to_its_base_is_a_conflict()
    {
        Assert.IsType<KbRefreshResult.Conflict>(KbProposalRefresher.Merge(Base, Base, "@@ -3,1 +3,1 @@\n-nothing like it\n+x\n"));
    }

    [Theory]
    [InlineData("no hunk here")]
    [InlineData("@@ -3,1 +3,1 @@\n?oops\n")]
    public void A_malformed_diff_or_one_without_hunks_is_malformed(string diff)
    {
        Assert.IsType<KbRefreshResult.Malformed>(KbProposalRefresher.Merge(Base, Base, diff));
    }

    [Fact]
    public void The_same_change_on_both_sides_merges_once()
    {
        var ours = Base.Replace("one", "ONE", StringComparison.Ordinal);

        var result = Assert.IsType<KbRefreshResult.Merged>(KbProposalRefresher.Merge(Base, ours, Diff));

        Assert.Equal(ours, result.Text);
        Assert.Equal("", KbProposalRefresher.UnifiedDiff(ours, result.Text));
    }

    [Fact]
    public void A_refresh_keeps_the_id_and_fingerprint_adds_a_revision_and_keeps_the_old_content_in_the_history()
    {
        var added = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/a.md", Diff, ["1"]), "The diff does not apply.", "abc")!;
        var original = added.Fingerprint;

        Assert.True(_store.Refresh(added.Id, "@@ -3,1 +3,1 @@\n-one\n+uno\n", "def"));

        var now = _store.Get(added.Id)!;
        Assert.Equal((2, "def", ""), (now.Revision, now.BaseCommit, now.RewriteReason));
        Assert.NotNull(_store.RefreshedAt(added.Id));
        Assert.Null(_store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/a.md", Diff, ["1"])));
        _store.Reject(added.Id);
        Assert.True(_store.IsRejected(added));
        Assert.Equal(original, added.Fingerprint);
    }

    [Fact]
    public void A_conflict_is_remembered_for_the_current_revision_only()
    {
        var p = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/a.md", Diff, ["1"]))!;
        Assert.False(_store.HasConflict(p));

        _store.RecordConflict(p.Id);

        Assert.True(_store.HasConflict(_store.Get(p.Id)!));
        Assert.Equal(Diff, _store.Get(p.Id)!.Content);
    }

    [Fact]
    public void Old_rows_read_back_with_no_base_commit_revision_1_and_not_edited()
    {
        var p = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/a.md", Diff, ["1"]))!;

        var read = _store.Get(p.Id)!;

        Assert.Equal(("", 1, false), (read.BaseCommit, read.Revision, read.Edited));
    }

    [Fact]
    public void Refreshed_then_accepted_edited_and_refreshed_then_rejected_proposals_count_once_under_the_original_version()
    {
        var one = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/a.md", "@@ -1 +1 @@\n-a\n+b\n", ["1"]) { KeeperPromptVersion = "v1" })!;
        var two = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/b.md", "@@ -1 +1 @@\n-a\n+c\n", ["1"]) { KeeperPromptVersion = "v1" })!;
        var three = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/c.md", "@@ -1 +1 @@\n-a\n+d\n", ["1"]) { KeeperPromptVersion = "v1" })!;
        _store.Refresh(one.Id, "@@ -1 +1 @@\n-x\n+b\n", "c1");
        _store.Accept(one.Id);
        Assert.True(_store.AcceptEdited(two.Id, "edited"));
        _store.Refresh(three.Id, "@@ -1 +1 @@\n-x\n+d\n", "c1");
        _store.Reject(three.Id);

        var stats = Assert.Single(_store.KeeperStats());

        Assert.Equal(("v1", 2, 1, 0), (stats.Version, stats.Accepted, stats.Rejected, stats.Pending));
        Assert.True(_store.Get(two.Id)!.Edited);
    }
}
