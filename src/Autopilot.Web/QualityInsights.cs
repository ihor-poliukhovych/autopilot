using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>Gathers the stored facts of a project for the quality metrics of the Insights panel (task 678).</summary>
public static class QualityInsights
{
    /// <summary>A task is near the gate cap from this share of a limit.</summary>
    public const double NearCapShare = 0.8;

    /// <param name="inRelease">Which task ids count (the release selection); null counts every task.</param>
    public static IReadOnlyList<QualityMetric> For(ProjectScope scope, DateTimeOffset now, Func<string, bool>? inRelease = null)
    {
        var counts = inRelease ?? (_ => true);
        var agentRuns = scope.AgentRuns.All().Where(r => counts(r.TaskId)).ToList();
        var runs = scope.Runs.List().Where(r => counts(r.WorkItemId)).ToList();
        var gate = LoadGate(scope);
        var tasks = new List<QualityTask>();
        var ids = agentRuns.Where(r => r.Role != AgentRunRoles.Master).Select(r => r.TaskId).Concat(runs.Select(r => r.WorkItemId)).Distinct(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var mine = agentRuns.Where(r => r.TaskId == id).ToList();
            var myRuns = runs.Where(r => r.WorkItemId == id).ToList();
            var merged = myRuns.Where(r => r.HumanDecision == HumanDecision.Merged).OrderByDescending(r => r.HumanDecidedAt).FirstOrDefault();
            var facts = merged is null ? null : ReadFacts(ProjectPaths.RunFolder(scope.Project.RepositoryFolder, id, scope.DataFolder), GateLimitResolver.Resolve(null, gate, LabelsOf(scope, id)));
            var costs = mine.Where(r => r.CostUsd is not null).ToList();
            tasks.Add(new QualityTask(
                id,
                merged?.HumanDecidedAt,
                mine.Any(r => r.Role == AgentRunRoles.Reviewer && r.Succeeded == true),
                myRuns.Any(r => r.GateVerdict is not null),
                facts?.Lines, facts?.Files, facts?.NearCap ?? false,
                mine.Any(r => r.Attempt > 1 || (r.Role == AgentRunRoles.Builder && r.Round >= 2)),
                costs.Count == 0 ? null : costs.Sum(r => r.CostUsd!.Value)));
        }

        var waits = new List<QualityWait>();
        var latest = scope.Runs.LastRuns();
        foreach (var run in runs.Where(r => r.WouldMerge))
        {
            if (run.HumanDecidedAt is { } answered) waits.Add(new QualityWait(run.FinishedAt, answered));
            else if (latest.TryGetValue(run.WorkItemId, out var last) && last.Id == run.Id) waits.Add(new QualityWait(run.FinishedAt, null));
        }

        if (scope.LocalTasks is { } local)
        {
            foreach (var task in local.List(includeClosed: true).Where(t => counts(t.Id)))
            {
                var questions = TaskQuestions.For(scope, task.Id);
                for (var i = 0; i < questions.Count; i++)
                {
                    var q = questions[i];
                    if (q.AnsweredAt is { } at) waits.Add(new QualityWait(q.AskedAt, at));
                    else if (i == questions.Count - 1 && !task.Closed) waits.Add(new QualityWait(q.AskedAt, null));
                }
            }
        }

        var decisions = runs.Where(r => r.HumanDecision is not null)
            .Select(r => new QualityDecision(r.WouldMerge, r.HumanDecision == HumanDecision.Merged, r.HumanDecidedAt)).ToList();
        return QualityMetrics.Build(new QualityInput(tasks, waits, decisions, now));
    }

    /// <summary>Collects the facts of the funnel by week (task 1069) with the same release selection as <see cref="For"/>.</summary>
    public static async Task<QualityFunnel> FunnelForAsync(ProjectScope scope, DateTimeOffset now, int weeks, Func<string, bool>? inRelease, CancellationToken ct = default)
    {
        var counts = inRelease ?? (_ => true);
        var calls = scope.AgentRuns.All()
            .Where(r => counts(r.TaskId) && r.Role != AgentRunRoles.Master && !AgentRunRoles.IsHarnessStep(r.Role) && !r.Skipped)
            .Select(r => new FunnelCall(r.TaskId, r.StartedAt)).ToList();
        var runs = scope.Runs.List().Where(r => counts(r.WorkItemId))
            .Select(r => new FunnelRun(r.WorkItemId, r.StartedAt, r.FinishedAt, r.Outcome, r.GateVerdict, r.WouldMerge,
                r.HumanDecision is { } d ? d == HumanDecision.Merged : null, r.HumanDecidedAt, r.Message, r.StoppedByUsageLimit)).ToList();
        var triage = new List<FunnelTriage>();
        if (Directory.Exists(scope.Triage.Folder))
        {
            foreach (var file in Directory.EnumerateFiles(scope.Triage.Folder, "*.json"))
            {
                if (await scope.Triage.LoadRecordAsync(Path.GetFileNameWithoutExtension(file), ct).ConfigureAwait(false) is not { } record || !counts(record.Id)) continue;
                triage.Add(new FunnelTriage(record.Id, record.Title, record.TriagedAt, record.Result.Label == Autopilot.Core.TriageLabel.AgentReady));
            }
        }

        return QualityMetrics.Funnel(new FunnelInput(now, triage, runs, calls), weeks);
    }

    private static IReadOnlyList<string>? LabelsOf(ProjectScope scope, string id) =>
        scope.LocalTasks is { } local && LocalTaskService.TryParseNumber(id, out var number) ? local.Get(number)?.Labels : null;

    /// <summary>
    /// The task ids of the release selection, or null when it shows everything. Closed local tasks count too. A task
    /// whose release cannot be read (a tracker item that is not open any more) belongs to no selection.
    /// </summary>
    public static async Task<Func<string, bool>?> InReleaseAsync(ProjectScope scope, string? selection, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(selection) || string.Equals(selection, ReleaseCatalog.All, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        IEnumerable<(string Id, string? Release)> tasks;
        if (scope.LocalTasks is { } local)
        {
            var catalog = new ReleaseCatalog(ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Releases);
            tasks = local.List(includeClosed: true).Select(t => (t.Id, catalog.ReleaseOf(t.Labels, null)));
        }
        else
        {
            tasks = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).Select(e => (e.Id, e.Release));
        }

        var ids = tasks.Where(t => ReleaseCatalog.Matches(selection, t.Release)).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return ids.Contains;
    }

    private static GateConfig LoadGate(ProjectScope scope)
    {
        try
        {
            return ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Gate;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new GateConfig();
        }
    }

    private sealed record Facts(int Lines, int Files, bool NearCap);

    /// <summary>Changed lines and files from the <c>gate.json</c> of the task's run folder; null when it is missing or unreadable.</summary>
    private static Facts? ReadFacts(string folder, EffectiveGateLimits limits)
    {
        try
        {
            var file = Path.Combine(folder, GateReport.FileName);
            if (!File.Exists(file)) return null;
            using var json = JsonDocument.Parse(File.ReadAllText(file));
            var root = json.RootElement;
            int Get(string name) => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
            var files = Get("filesChanged");
            var source = Get("sourceLinesChanged");
            var sourceFiles = root.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Count(f => !(f.TryGetProperty("test", out var t) && t.ValueKind == JsonValueKind.True))
                : files;
            var near = source >= limits.MaxSourceLinesChanged * NearCapShare || sourceFiles >= limits.MaxFilesChanged * NearCapShare;
            return new Facts(source + Get("testLinesChanged"), files, near);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
