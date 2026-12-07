using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class ParkCodeTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public void Migration_025_adds_the_code_column_to_pool_parked()
    {
        using var connection = new Ws(_temp).Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM pragma_table_info('pool_parked')";
        var names = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                names.Add(reader.GetString(0));
            }
        }

        Assert.Contains("code", names);
    }

    [Fact]
    public void The_store_writes_and_reads_the_code_and_a_row_without_one_reads_null()
    {
        var state = new PoolStateStore(new Ws(_temp), "demo");
        var at = new DateTimeOffset(2026, 12, 5, 1, 0, 0, TimeSpan.Zero);
        state.Park("1", null, "text", at, ParkCode.ResearchFailed);
        state.Park("2", null, "text", at);

        var rows = state.Parked().ToDictionary(p => p.WorkItemId);
        Assert.Equal("ResearchFailed", rows["1"].Code);
        Assert.Null(rows["2"].Code);
    }

    public static TheoryData<ParkCode> AllCodes() => [.. Enum.GetValues<ParkCode>()];

    [Theory]
    [MemberData(nameof(AllCodes))]
    public void The_recheck_decides_from_the_code_whatever_the_reason_says(ParkCode code)
    {
        var expected = ParkCodes.Of(code).Recheck;

        // The reason is neutral, and then it is a word that used to decide: the code wins.
        foreach (var reason in new[] { "whatever", "It waits for task 5; the retries are used up; a defect in Autopilot." })
        {
            var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, ParkCodes.Name(code));
            Assert.Equal(expected, PoolParkedRecheck.Classify(parked, [], []));
        }

        Assert.Equal(expected is not null, ParkCodes.Of(code).RecheckPutsBack);
    }

    // One reason per marker that today's words read, and the code migration 025 and ParkCodes.Infer must give it.
    public static TheoryData<string, ParkCode?> Markers() => new()
    {
        { ParkTexts.Blocked([new BlockedFile("a.cs")], "It failed and the retries are used up."), ParkCode.BlockedFiles },
        { ParkTexts.Stays("a person looks", "It failed and the retries are used up."), ParkCode.StaysForYou },
        { ParkTexts.AlreadyDonePrefix + ": proof", ParkCode.AlreadyDone },
        { "The task is still not ready. Triage says needs-human: Already done: the command exists.", ParkCode.AlreadyDoneLegacy },
        { "It depends on a task that did not finish (task 314 was not completed).", ParkCode.DependencyParked },
        { "The master already made 100 decisions in this run.", ParkCode.DecisionLimit },
        { "Waiting: the triage of this task is running in cli (process 12) and no stored result exists yet.", ParkCode.TriageElsewhere },
        { ParkTexts.MasterStopped(2, "needs-human", "too large"), ParkCode.MasterStopped },
        { "The pool master did not decide.", ParkCode.AlwaysHuman },
        { "That step is irreversible.", ParkCode.AlwaysHuman },
        { "Triage says the question is about secrets, which is always left to a person.", ParkCode.AlwaysHuman },
        { "Only a person decides this.", ParkCode.AlwaysHuman },
        { "The pool master gave no answer.", ParkCode.AlwaysHuman },
        { "The pool master suspects a defect in Autopilot (bug task 5): x", ParkCode.AlwaysHuman },
        { "Too many decisions in this run.", ParkCode.AlwaysHuman },
        { "It failed 2 time(s) and the retries are used up: boom", ParkCode.RetriesUsedUp },
        { "Build or tests failed after merging task 7 into integration/x; the merge was undone.", ParkCode.MergeUndone },
        { "The merge gate rejected the change (2 finding(s)).", ParkCode.MergeUndone },
        { "Build or tests failed after merging task 7 into integration/x; the merge was undone. Unable to create 'x/.git/index.lock'", ParkCode.MergeUndoneInfrastructure },
        { "Build or tests failed after merging task 7 into integration/x; the merge was undone. Missing dependency Foo.", ParkCode.MergeUndoneNotReady },
        { "Unable to create 'x/.git/index.lock': File exists.", ParkCode.TransientLock },
        { "Error creating worktree for the task.", ParkCode.TransientLock },
        { "fatal: 'x' is already checked out at 'y'", ParkCode.TransientLock },
        { "The file is in use by another process.", ParkCode.TransientLock },
        { "You've hit your 5-hour limit. It resets at 19:00.", ParkCode.TransientLock },
        { "Claude Code is not logged in.", ParkCode.TransientLock },
        { "The Claude service is overloaded.", ParkCode.TransientLock },
        { "It waits for tasks that can never finish first (a dependency cycle).", ParkCode.DependencyCycle },
        { "The answer given in Autopilot mode was undone; a person answers this question.", ParkCode.AnswerUndone },
        { "Triage says the task is not ready: it is too large.", ParkCode.NotReady },
        { "The task could not be triaged: boom", ParkCode.NotReady },
        { "Triage marked the task needs-human, and it cannot be answered: boom", ParkCode.NotReady },
        { "It is waiting for a decision.", ParkCode.Waiting },
        { "It waits for task 3.", ParkCode.Waiting },
        { "It depends on a task that did not finish (task 3).", ParkCode.Waiting },
        { "It failed 3 time(s) and the retries are used up: the migration is irreversible", ParkCode.RetriesUsedUpStays },
        { "Build or tests failed after merging task 7 into integration/x; the merge was undone. A person decides.", ParkCode.MergeUndone },
        { "The task is still not ready. Triage says needs-human: dropping the column is irreversible.", ParkCode.NotReadyStays },
        { ParkTexts.Blocked([new BlockedFile("a.cs")], "It failed 3 time(s) and the retries are used up: irreversible"), ParkCode.BlockedFilesStays },
        { "Something new.", null },
    };

    private const string MigrationResource = "Autopilot.Core.Migrations.025-pool-parked-code.sql";

    [Theory]
    [MemberData(nameof(Markers))]
    public void Migration_025_sets_the_code_of_an_existing_row_from_its_marker(string reason, ParkCode? expected)
    {
        using var connection = new Ws(_temp).Open();
        Exec(connection, "INSERT INTO pool_parked (project_key, work_item_id, category, reason, parked_at, code) VALUES ('demo', '1', NULL, $r, '2026-12-01T00:00:00.0000000+00:00', NULL)", ("$r", reason));

        // The column exists already (the workspace is migrated), so the script runs without its ALTER: the data step alone.
        using var stream = typeof(Ws).Assembly.GetManifestResourceStream(MigrationResource)!;
        using var script = new StreamReader(stream);
        var update = string.Join('\n', script.ReadToEnd().Split('\n').Where(l => !l.StartsWith("ALTER TABLE", StringComparison.Ordinal)));
        Exec(connection, update);

        using var read = connection.CreateCommand();
        read.CommandText = "SELECT code FROM pool_parked WHERE work_item_id = '1'";
        var stored = read.ExecuteScalar() as string;
        Assert.Equal(expected is { } e ? ParkCodes.Name(e) : null, stored);

        // The text fallback for a row that has no code reads the same words in the same order.
        Assert.Equal(expected, ParkCodes.Infer(reason));
    }

    [Fact]
    public void A_merge_check_that_timed_out_is_an_infrastructure_park()
    {
        var reason = "Build or tests failed after merging task 7 into integration/x; the merge was undone. "
            + Autopilot.Core.Facts.GateTimeout.Message(TimeSpan.FromMinutes(120), "the merged branch (test)");

        Assert.Equal(ParkCode.MergeUndoneInfrastructure, ParkCodes.Infer(reason));
    }

    [Fact]
    public void Migration_025_keeps_a_code_that_is_already_set()
    {
        using var connection = new Ws(_temp).Open();
        Exec(connection, "INSERT INTO pool_parked (project_key, work_item_id, category, reason, parked_at, code) VALUES ('demo', '1', NULL, 'The retries are used up.', '2026-12-01T00:00:00.0000000+00:00', 'Defect')");
        using var stream = typeof(Ws).Assembly.GetManifestResourceStream(MigrationResource)!;
        using var script = new StreamReader(stream);
        Exec(connection, string.Join('\n', script.ReadToEnd().Split('\n').Where(l => !l.StartsWith("ALTER TABLE", StringComparison.Ordinal))));

        using var read = connection.CreateCommand();
        read.CommandText = "SELECT code FROM pool_parked";
        Assert.Equal("Defect", read.ExecuteScalar());
    }

    private static void Exec(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    // What the re-check made of each of these reasons before codes existed (the text markers), per site whose reason
    // carries a message. The site picks its code through ParkCodes.ForText, and the table must give the same result.
    [Theory]
    [InlineData(ParkCode.NotMadeReady, "The task could not be made ready: the task is not ready: needs a question answered.", PoolParkedRecheck.Cause.NotReady)]
    [InlineData(ParkCode.NotMadeReady, "The task could not be made ready: boom", null)]
    [InlineData(ParkCode.Interrupted, "Interrupted by an unexpected error (InvalidOperationException): waiting for task 3", PoolParkedRecheck.Cause.NotReady)]
    [InlineData(ParkCode.Interrupted, "Interrupted by an unexpected error (InvalidOperationException): boom", null)]
    [InlineData(ParkCode.Interrupted, "Interrupted: a file or folder of the task is in use by another process (x). It can be tried again.", PoolParkedRecheck.Cause.Infrastructure)]
    [InlineData(ParkCode.SetupRefused, "The setup task must be merged first: it is waiting in the pool.", PoolParkedRecheck.Cause.NotReady)]
    [InlineData(ParkCode.SetupRefused, "The setup task must be merged first.", null)]
    public void A_site_whose_reason_carries_a_message_gives_the_result_the_text_markers_gave(ParkCode fallback, string reason, PoolParkedRecheck.Cause? before)
    {
        var code = ParkCodes.ForText(reason, fallback);

        var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, ParkCodes.Name(code));
        Assert.Equal(before, PoolParkedRecheck.Classify(parked, [], []));
    }

    // The not-ready sites that carry free text (triage detail, exception message): stay words, used-up retries and
    // infrastructure words still win over the not-ready words, so the re-check result is the one the markers gave.
    [Theory]
    [InlineData("The task is still not ready. Triage says needs-human: Dropping the column is irreversible; a person decides.", null)]
    [InlineData("The task could not be triaged: a person decides this one.", null)]
    [InlineData("Triage marked the task needs-human, and it cannot be answered: the retries are used up", PoolParkedRecheck.Cause.UsedUpRetries)]
    [InlineData("Triage marked the task needs-human, and it cannot be answered: could not create the worktree", PoolParkedRecheck.Cause.Infrastructure)]
    [InlineData("The task is still not ready. Triage says needs-human: pick a name.", PoolParkedRecheck.Cause.NotReady)]
    [InlineData("The task could not be triaged: boom", PoolParkedRecheck.Cause.NotReady)]
    public void A_not_ready_site_gives_the_result_the_text_markers_gave(string reason, PoolParkedRecheck.Cause? before)
    {
        var code = ParkCodes.ForNotReadyText(reason);

        var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, ParkCodes.Name(code));
        Assert.Equal(before, PoolParkedRecheck.Classify(parked, [], []));
        if (before is null)
        {
            Assert.Equal(PoolWaitCodes.Question, PoolWaiting.Classify("1", "parked", parked, null, null, false).Code);
        }
    }

    [Theory]
    [InlineData("Task 7 conflicts with what is already in integration/x. A person has to resolve it.", PoolWaitCodes.Parked, null)]
    [InlineData("The task branch is the integration branch itself.", PoolWaitCodes.Parked, null)]
    [InlineData("The merge was undone: the gate rejected it.", PoolWaitCodes.GateFinding, null)]
    [InlineData("The merge was undone: could not take index.lock", PoolWaitCodes.GateFinding, PoolParkedRecheck.Cause.Infrastructure)]
    [InlineData("The merge was undone: the build is waiting for a dependency", PoolWaitCodes.GateFinding, PoolParkedRecheck.Cause.NotReady)]
    public void A_failed_merge_shows_as_the_text_markers_showed_it(string message, string waitCode, PoolParkedRecheck.Cause? before)
    {
        var code = ParkCodes.ForText(message, ParkCode.Interrupted);

        var parked = new ParkedTask("1", null, message, DateTimeOffset.UnixEpoch, ParkCodes.Name(code));
        Assert.Equal(waitCode, PoolWaiting.Classify("1", "parked", parked, null, null, false).Code);
        Assert.Equal(before, PoolParkedRecheck.Classify(parked, [], []));
    }

    // The used-up site: a stay word in the failure text keeps the task for a person, as the text markers did.
    [Theory]
    [InlineData("It failed 3 time(s) and the retries are used up: reviewer says the migration is irreversible", ParkCode.RetriesUsedUpStays, null)]
    [InlineData("It failed 3 time(s) and the retries are used up: the pool master did not decide", ParkCode.RetriesUsedUpStays, null)]
    [InlineData("It failed 3 time(s) and the retries are used up: boom", ParkCode.RetriesUsedUp, PoolParkedRecheck.Cause.UsedUpRetries)]
    public void A_used_up_park_with_a_stay_word_is_not_rechecked_and_a_plain_one_is(string reason, ParkCode expectedCode, PoolParkedRecheck.Cause? before)
    {
        var code = ParkCodes.ForUsedUpText(reason);
        Assert.Equal(expectedCode, code);

        var parked = new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, ParkCodes.Name(code));
        Assert.Equal(before, PoolParkedRecheck.Classify(parked, [], []));
        Assert.Equal(PoolWaitCodes.RetriesUsed, PoolWaiting.Classify("1", "parked", parked, null, null, false).Code);
    }

    [Fact]
    public void A_code_survives_what_the_recheck_writes_ahead_of_the_reason()
    {
        var state = new PoolStateStore(new Ws(_temp), "demo");
        var at = new DateTimeOffset(2026, 12, 5, 1, 0, 0, TimeSpan.Zero);
        state.Park("1", null, ParkTexts.Stays("a person looks", "It failed and the retries are used up."), at, ParkCode.RetriesUsedUp);

        Assert.Equal(PoolParkedRecheck.Cause.UsedUpRetries, PoolParkedRecheck.Classify(state.Parked()[0], [], []));
    }

    [Theory]
    [MemberData(nameof(AllCodes))]
    public void Every_code_is_in_the_property_table_and_the_page_follows_it(ParkCode code)
    {
        var props = ParkCodes.Of(code);
        var parked = new ParkedTask("1", null, "whatever", DateTimeOffset.UnixEpoch, ParkCodes.Name(code));

        var wait = PoolWaiting.Classify("1", "parked", parked, null, null, false);

        Assert.Equal(props.Group, wait.Group);
        Assert.Equal(props.WaitCode, wait.Code);
        Assert.Equal(props.NeedsPerson, wait.Group == PoolWaitGroup.You);
    }
}
