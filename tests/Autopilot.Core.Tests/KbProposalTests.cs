using Autopilot.Core.Knowledge;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class KbProposalTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly KbProposalStore _store;

    public KbProposalTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _store = new KbProposalStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static KbProposal Change(string content = "@@ -1 +1 @@\n-a\n+b\n", string target = "kb/a.md", params string[] tasks) =>
        new(KbProposalKind.ChangeEntry, target, content, tasks.Length == 0 ? ["1"] : tasks);

    [Fact]
    public void Model_has_three_kinds_and_requires_a_source_task()
    {
        Assert.Equal(["NewEntry", "ChangeEntry", "MarkStale"], Enum.GetNames<KbProposalKind>());
        Assert.Throws<ArgumentException>(() => new KbProposal(KbProposalKind.NewEntry, "kb/x.md", "text", []));
        Assert.Throws<ArgumentException>(() => new KbProposal(KbProposalKind.NewEntry, "kb/x.md", "text", [" "]));
        Assert.Throws<ArgumentException>(() => new KbProposal(KbProposalKind.ChangeEntry, "kb/x.md", "", ["1"]));
        Assert.Equal(["1", "2"], new KbProposal(KbProposalKind.MarkStale, "kb/x.md", "", ["1", "2", "1"]).SourceTaskIds);
    }

    [Fact]
    public void Fingerprint_depends_on_kind_target_and_content_only()
    {
        Assert.Equal(Change(tasks: "1").Fingerprint, Change(tasks: "2").Fingerprint);
        Assert.NotEqual(Change().Fingerprint, Change("other").Fingerprint);
        Assert.NotEqual(Change().Fingerprint, Change(target: "kb/b.md").Fingerprint);
    }

    [Fact]
    public void Store_round_trips_all_fields()
    {
        var added = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, "kb/a.md", "@@ diff @@", ["7", "9"], "why"));

        var loaded = Assert.Single(_store.List());
        Assert.Equal(added!.Id, loaded.Id);
        Assert.Equal(KbProposalKind.ChangeEntry, loaded.Kind);
        Assert.Equal("kb/a.md", loaded.TargetPath);
        Assert.Equal("@@ diff @@", loaded.Content);
        Assert.Equal(["7", "9"], loaded.SourceTaskIds);
        Assert.Equal("why", loaded.Reason);
        Assert.Equal(KbProposalStatus.Pending, loaded.Status);
    }

    [Fact]
    public void List_filters_by_status_and_accept_and_reject_decide_once()
    {
        var a = _store.Add(Change("one"))!;
        var b = _store.Add(Change("two"))!;
        _store.Add(Change("three"));

        Assert.True(_store.Accept(a.Id));
        Assert.True(_store.Reject(b.Id));
        Assert.False(_store.Accept(a.Id));
        Assert.False(_store.Reject(b.Id));

        Assert.Single(_store.List(KbProposalStatus.Accepted));
        Assert.Single(_store.List(KbProposalStatus.Rejected));
        Assert.Single(_store.List(KbProposalStatus.Pending));
        Assert.Equal(3, _store.List().Count);
        Assert.NotNull(_store.Get(a.Id)!.DecidedAt);
    }

    [Fact]
    public void A_rejected_proposal_is_not_added_again_but_a_different_one_for_the_same_target_is()
    {
        var first = _store.Add(Change("one", "kb/a.md", "1"))!;
        _store.Reject(first.Id);

        Assert.True(_store.IsRejected(Change("one", "kb/a.md", "5")));
        Assert.Null(_store.Add(Change("one", "kb/a.md", "5")));
        Assert.NotNull(_store.Add(Change("different", "kb/a.md", "5")));
        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public void The_rejection_record_holds_kind_target_and_content_hash()
    {
        var proposal = Change("one");
        _store.Reject(_store.Add(proposal)!.Id);

        using var connection = _workspace.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, target_path, content_hash, fingerprint FROM kb_rejected_proposals";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal("ChangeEntry", reader.GetString(0));
        Assert.Equal("kb/a.md", reader.GetString(1));
        Assert.Equal(proposal.ContentHash, reader.GetString(2));
        Assert.Equal(proposal.Fingerprint, reader.GetString(3));
    }

    [Fact]
    public void Storing_and_rejecting_never_touch_knowledge_base_files()
    {
        var kb = Path.Combine(_temp, "kb");
        Directory.CreateDirectory(kb);
        var file = Path.Combine(kb, "a.md");
        File.WriteAllText(file, "original");
        var stamp = File.GetLastWriteTimeUtc(file);

        var added = _store.Add(new KbProposal(KbProposalKind.ChangeEntry, file, "@@ diff @@", ["1"]))!;
        _store.Add(new KbProposal(KbProposalKind.NewEntry, Path.Combine(kb, "new.md"), "text", ["1"]));
        _store.Accept(added.Id);
        _store.Reject(_store.List(KbProposalStatus.Pending)[0].Id);

        Assert.Equal("original", File.ReadAllText(file));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Equal(["a.md"], Directory.GetFiles(kb).Select(f => Path.GetFileName(f)!).ToArray());
    }

    [Fact]
    public void Migration_17_applies_to_a_fresh_workspace_and_to_a_version_16_one_keeping_data()
    {
        Assert.True(Ws.LatestVersion >= 39);

        var path = Path.Combine(_temp, "old");
        var old = new Ws(path);
        using (var connection = old.Open())
        {
            Run(connection, "INSERT INTO pool_status (project_key, work_item_id, state, detail, since) VALUES ('demo', '9', 'running', 'slot 1', '2026-11-28T01:00:00.0000000+00:00')");
            Run(connection, "DROP TABLE kb_proposals; DROP TABLE kb_rejected_proposals; ALTER TABLE pool_integration DROP COLUMN reviewed_head_sha; ALTER TABLE projects DROP COLUMN last_intake_note; ALTER TABLE projects DROP COLUMN last_intake_at; ALTER TABLE projects DROP COLUMN last_synced_at; DROP INDEX IF EXISTS ix_pool_run_events_project; ALTER TABLE pool_run_events DROP COLUMN project_key; ALTER TABLE runs DROP COLUMN model; ALTER TABLE runs DROP COLUMN model_source; ALTER TABLE runs DROP COLUMN effort; ALTER TABLE runs DROP COLUMN effort_source; ALTER TABLE pool_parked DROP COLUMN code; ALTER TABLE pool_decisions DROP COLUMN chosen_option; ALTER TABLE pool_decisions DROP COLUMN options_json; ALTER TABLE pool_decisions DROP COLUMN carried_from; ALTER TABLE pool_status DROP COLUMN step; ALTER TABLE task_locks DROP COLUMN token; ALTER TABLE task_locks DROP COLUMN expires_at; ALTER TABLE project_locks DROP COLUMN token; ALTER TABLE project_locks DROP COLUMN expires_at; DELETE FROM schema_version WHERE version >= 17;");
        }

        SqliteConnection.ClearAllPools();
        using var reopened = new Ws(path).Open();
        Assert.Equal(1L, Scalar(reopened, "SELECT COUNT(*) FROM pool_status WHERE work_item_id = '9'"));
        Assert.Equal((long)Ws.LatestVersion, Scalar(reopened, "SELECT MAX(version) FROM schema_version"));
        Assert.Equal(0L, Scalar(reopened, "SELECT COUNT(*) FROM kb_proposals"));
        Assert.Equal(0L, Scalar(reopened, "SELECT COUNT(*) FROM kb_rejected_proposals"));

        using var fresh = _workspace.Open();
        Assert.Equal((long)Ws.LatestVersion, Scalar(fresh, "SELECT MAX(version) FROM schema_version"));
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
