using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Runs;

public enum HumanDecision
{
    Merged,
    Rejected,
}

/// <summary>Where the recorded <see cref="HumanDecision"/> came from (task 1068).</summary>
public enum DecisionSource
{
    /// <summary>A person said so: <c>autopilot decide</c>, the Merge button, or a decision recorded before sources existed.</summary>
    Person,

    /// <summary>The task branch reached the base branch with no commit after the gated head.</summary>
    Merged,

    /// <summary>The task branch reached the base branch with commits after the gated head: a person changed it first.</summary>
    MergedWithChanges,

    /// <summary>The task's merge is no longer in the integration branch.</summary>
    TakenOut,

    /// <summary>A commit in the integration branch reverts the task's merge.</summary>
    Reverted,

    /// <summary>The task was closed and its branch never reached the base branch.</summary>
    ClosedUnmerged,
}

/// <summary>
/// One implement run. <see cref="GateVerdict"/> is "passed" or "rejected", or null when the run never
/// reached the gate. <see cref="WouldMerge"/> is true when the gate passed: the run is a draft a person
/// can merge. <see cref="HumanDecision"/> is what the person did later. <see cref="PullRequest"/> is the address of the
/// draft pull request the run published on the tracker (#495), null when it published only the local bundle.
/// </summary>
public sealed record RunRecord(
    long Id,
    string ProjectKey,
    string WorkItemId,
    string? JobId,
    DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt,
    string Outcome,
    string? GateVerdict,
    bool HighRisk,
    bool WouldMerge,
    HumanDecision? HumanDecision,
    DateTimeOffset? HumanDecidedAt,
    string? Branch,
    string? Message,
    string? Model = null,
    string? ModelSource = null,
    string? Effort = null,
    string? EffortSource = null,
    string? PullRequest = null,
    string? GatedHead = null,
    DecisionSource? DecisionSource = null)
{
    /// <summary>The decision as a person reads it, with where it came from; null before a decision.</summary>
    public string? DecisionText => HumanDecision is not { } d ? null
        : DecisionSource is null or Runs.DecisionSource.Person ? d.ToString().ToLowerInvariant()
        : $"{d.ToString().ToLowerInvariant()} ({DecisionSources.Phrase(DecisionSource.Value)})";

    /// <summary>
    /// The run did not fail on its task: the Claude Code account hit its usage limit. A run that reached the gate
    /// is never one, so a gate finding that quotes such a message stays what it is.
    /// </summary>
    public bool StoppedByUsageLimit =>
        GateVerdict is null
        && (string.Equals(Outcome, "failed", StringComparison.OrdinalIgnoreCase) || string.Equals(Outcome, "notready", StringComparison.OrdinalIgnoreCase))
        && Evals.UsageLimit.IsUsageLimit(Message);

    /// <summary>The outcome as a person reads it: the pause and its reset time for such a run, otherwise the stored outcome.</summary>
    public string OutcomeText => StoppedByUsageLimit
        ? Evals.UsageLimit.PausedText(Evals.UsageLimit.ResetTimeAt(Message, FinishedAt, TimeZoneInfo.Local), TimeZoneInfo.Local)
        : Outcome;
}

/// <summary>
/// Counts for trust levels. <see cref="Agreed"/> of <see cref="Decided"/>: how often the person did what the
/// gate would have done. <see cref="GateTooLenient"/> counts drafts the gate passed and the person rejected;
/// <see cref="GateTooStrict"/> counts drafts the gate rejected and the person merged anyway.
/// <see cref="Regressions"/> counts the regression links of the project (task 681); it changes no trust level.
/// </summary>
public sealed record RunStats(int TotalRuns, int GatePassed, int GateRejected, int Decided, int Agreed, int GateTooLenient, int GateTooStrict, int Regressions = 0, int AgreedWithChanges = 0, int Derived = 0)
{
    /// <summary>Agreed divided by decided, or null before any decision.</summary>
    public double? AgreementRate => Decided == 0 ? null : (double)Agreed / Decided;
}

/// <summary>The words for a <see cref="DecisionSource"/>.</summary>
public static class DecisionSources
{
    public static string Phrase(DecisionSource source) => source switch
    {
        DecisionSource.Person => "set by a person",
        DecisionSource.Merged => "merged unchanged",
        DecisionSource.MergedWithChanges => "merged after a person changed it",
        DecisionSource.TakenOut => "taken out of the integration branch",
        DecisionSource.Reverted => "reverted",
        DecisionSource.ClosedUnmerged => "closed without a merge",
        _ => source.ToString(),
    };

    /// <summary>The stored word: <c>merged-with-changes</c>.</summary>
    public static string Name(DecisionSource source) => source switch
    {
        DecisionSource.MergedWithChanges => "merged-with-changes",
        DecisionSource.TakenOut => "taken-out",
        DecisionSource.ClosedUnmerged => "closed-unmerged",
        _ => source.ToString().ToLowerInvariant(),
    };

    public static DecisionSource? Parse(string? name) => name switch
    {
        null or "" => null,
        "merged-with-changes" => DecisionSource.MergedWithChanges,
        "taken-out" => DecisionSource.TakenOut,
        "closed-unmerged" => DecisionSource.ClosedUnmerged,
        _ => Enum.TryParse<DecisionSource>(name, ignoreCase: true, out var parsed) ? parsed : null,
    };
}

/// <summary>Run history of a project, with the gate's verdict and the person's decision side by side.</summary>
public sealed class RunStore(Workspace.Workspace workspace, string projectKey)
{
    private const string Columns = "id, project_key, work_item_id, job_id, started_at, finished_at, outcome, gate_verdict, high_risk, would_merge, human_decision, human_decided_at, branch, message, model, model_source, effort, effort_source, pull_request, gated_head, decision_source";

    /// <param name="resolved">The model and effort the run used and their sources; null when not known.</param>
    public RunRecord Record(ImplementResult result, DateTimeOffset startedAt, string? jobId = null, Autopilot.Core.Models.ResolvedRole? resolved = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var verdict = result.Decision is null ? null : result.Decision.Outcome == GateOutcome.Passed ? "passed" : "rejected";
        using var connection = Open();
        Db.Execute(connection,
            "INSERT INTO runs (project_key, work_item_id, job_id, started_at, finished_at, outcome, gate_verdict, high_risk, would_merge, branch, message, model, model_source, effort, effort_source, pull_request, gated_head) " +
            "VALUES ($k, $i, $j, $s, $f, $o, $v, $h, $w, $b, $m, $md, $ms, $ef, $es, $pr, $gh)",
            ("$k", projectKey), ("$i", result.WorkItemId), ("$j", jobId), ("$s", Db.Stamp(startedAt)), ("$f", Db.Stamp(DateTimeOffset.UtcNow)),
            ("$o", result.Outcome.ToString().ToLowerInvariant()), ("$v", verdict), ("$h", result.Decision?.HighRisk == true ? 1 : 0),
            ("$w", verdict == "passed" ? 1 : 0), ("$b", result.BranchName), ("$m", result.Message),
            ("$md", resolved?.Model), ("$ms", resolved is null ? null : Autopilot.Core.Models.ModelResolver.SourceName(resolved.ModelSource)),
            ("$ef", resolved?.Effort), ("$es", resolved is null ? null : Autopilot.Core.Models.ModelResolver.SourceName(resolved.EffortSource)),
            ("$pr", PullRequestOf(result)), ("$gh", result.HeadCommit));
        using var last = Db.Command(connection, "SELECT last_insert_rowid()");
        return Get(Convert.ToInt64(last.ExecuteScalar()))!;
    }

    private SqliteConnection Open()
    {
        var connection = workspace.Open();
        try
        {
            EnsureColumns(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // These columns came after the table (#495, task 1068): added in place, with no numbered migration, so an older binary (it names
    // its columns) still opens the workspace, as the agent_runs columns do (D-030).
    private static void EnsureColumns(SqliteConnection connection)
    {
        foreach (var column in new[] { "pull_request", "gated_head", "decision_source" })
        {
            using (var info = Db.Command(connection, $"SELECT COUNT(*) FROM pragma_table_info('runs') WHERE name = '{column}'"))
            {
                if (Convert.ToInt64(info.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0)
                {
                    continue;
                }
            }

            try
            {
                Db.Execute(connection, $"ALTER TABLE runs ADD COLUMN {column} TEXT NULL");
            }
            catch (SqliteException)
            {
                // Another process added it first.
            }
        }
    }

    /// <summary>The draft pull request a published run made: its location when that is a web address; a local bundle folder is none.</summary>
    public static string? PullRequestOf(ImplementResult result) =>
        result.Outcome == ImplementOutcome.Published && Uri.TryCreate(result.Location, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? result.Location
            : null;

    public RunRecord? Get(long id)
    {
        using var connection = Open();
        return Db.Query(connection, Read, $"SELECT {Columns} FROM runs WHERE project_key = $k AND id = $i", ("$k", projectKey), ("$i", id)).FirstOrDefault();
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<RunRecord> List(string? workItemId = null, int? limit = null)
    {
        using var connection = Open();
        return Db.Query(connection, Read,
            $"SELECT {Columns} FROM runs WHERE project_key = $k AND ($i IS NULL OR work_item_id = $i) ORDER BY id DESC LIMIT $l",
            ("$k", projectKey), ("$i", workItemId), ("$l", limit ?? -1));
    }

    /// <summary>The newest run of each work item, by work item id.</summary>
    public IReadOnlyDictionary<string, RunRecord> LastRuns()
    {
        using var connection = Open();
        var rows = Db.Query(connection, Read,
            $"SELECT {Columns} FROM runs WHERE project_key = $k AND id IN (SELECT MAX(id) FROM runs WHERE project_key = $k GROUP BY work_item_id)",
            ("$k", projectKey));
        return rows.ToDictionary(r => r.WorkItemId, StringComparer.Ordinal);
    }

    /// <summary>Records what a person did with the run's draft. Returns false when there is no such run.</summary>
    public bool RecordDecision(long runId, HumanDecision decision)
    {
        using var connection = Open();
        return Db.Execute(connection, "UPDATE runs SET human_decision = $d, human_decided_at = $t, decision_source = $s WHERE project_key = $k AND id = $i",
            ("$d", decision.ToString().ToLowerInvariant()), ("$t", Db.Stamp(DateTimeOffset.UtcNow)), ("$s", DecisionSources.Name(DecisionSource.Person)), ("$k", projectKey), ("$i", runId)) > 0;
    }

    /// <summary>
    /// Records a decision worked out from what happened to the change (task 1068). It never replaces what a person said
    /// (<c>autopilot decide</c>, the Merge button). A revert may replace an earlier derived merge, as the change was merged first.
    /// Returns false when nothing was written.
    /// </summary>
    public bool RecordDerivedDecision(long runId, HumanDecision decision, DecisionSource source)
    {
        using var connection = Open();
        var replaceMerge = source == DecisionSource.Reverted ? 1 : 0;
        return Db.Execute(connection,
            "UPDATE runs SET human_decision = $d, human_decided_at = $t, decision_source = $s WHERE project_key = $k AND id = $i " +
            "AND (human_decision IS NULL OR ($r = 1 AND decision_source IN ('merged', 'merged-with-changes')))",
            ("$d", decision.ToString().ToLowerInvariant()), ("$t", Db.Stamp(DateTimeOffset.UtcNow)), ("$s", DecisionSources.Name(source)),
            ("$r", replaceMerge), ("$k", projectKey), ("$i", runId)) > 0;
    }

    /// <summary>A run <i>agrees</i> when the gate would have merged it and the person merged it, or the gate would not and the person did not.</summary>
    public RunStats Stats()
    {
        var runs = List();
        var decided = runs.Where(r => r.HumanDecision is not null).ToList();
        return new RunStats(
            runs.Count,
            runs.Count(r => r.GateVerdict == "passed"),
            runs.Count(r => r.GateVerdict == "rejected"),
            decided.Count,
            decided.Count(r => r.WouldMerge == (r.HumanDecision == Runs.HumanDecision.Merged)),
            decided.Count(r => r.WouldMerge && r.HumanDecision == Runs.HumanDecision.Rejected),
            decided.Count(r => !r.WouldMerge && r.HumanDecision == Runs.HumanDecision.Merged),
            new RegressionStore(workspace, projectKey).Total(),
            decided.Count(r => r.DecisionSource == Runs.DecisionSource.MergedWithChanges),
            decided.Count(r => r.DecisionSource is { } s && s != Runs.DecisionSource.Person));
    }

    private static RunRecord Read(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2), Db.StringOrNull(r, 3), Db.ParseStamp(r.GetString(4)), Db.ParseStamp(r.GetString(5)),
        r.GetString(6), Db.StringOrNull(r, 7), r.GetInt32(8) != 0, r.GetInt32(9) != 0,
        Db.StringOrNull(r, 10) is { } d ? Enum.Parse<HumanDecision>(d, ignoreCase: true) : null,
        Db.ParseStampOrNull(r, 11), Db.StringOrNull(r, 12), Db.StringOrNull(r, 13),
        Db.StringOrNull(r, 14), Db.StringOrNull(r, 15), Db.StringOrNull(r, 16), Db.StringOrNull(r, 17), Db.StringOrNull(r, 18),
        Db.StringOrNull(r, 19), DecisionSourceOf(Db.StringOrNull(r, 10), Db.StringOrNull(r, 20)));

    // A decision recorded before sources existed was a person's.
    private static DecisionSource? DecisionSourceOf(string? decision, string? source) =>
        decision is null ? null : DecisionSources.Parse(source) ?? DecisionSource.Person;
}
