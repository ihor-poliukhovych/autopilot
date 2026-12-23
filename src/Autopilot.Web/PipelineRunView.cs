using System.Globalization;
using Autopilot.Core;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>One stored step in the Cost block. A missing cost reads "n/a".</summary>
public sealed record PipelineCostRow(
    string Name, string StartedAt, decimal? CostUsd, string Amount,
    long InputTokens, long OutputTokens, long CacheReadTokens, long CacheCreationTokens, bool Running,
    bool UsageKnown = true, string? Tokens = null, long? ContextTokens = null, string? Context = null, int? Slice = null);

/// <summary>
/// The token total of one slice of a slice plan (task 629). <see cref="Tokens"/> reads "unknown" when no step of the slice
/// reported usage and says so when some did not; <see cref="Context"/> is the largest context a step reported, else "unknown".
/// </summary>
public sealed record PipelineSliceCost(
    int Slice, string Label, long InputTokens, long OutputTokens, long CacheTokens, long TotalTokens, int UnknownSteps, string Tokens,
    long? ContextTokens, string Context);

/// <summary>
/// The Cost block of a task: the total, the token sums and one row per step. <see cref="Tokens"/> is the task's token total as
/// text, "unknown" when no agent step reported usage, and marked incomplete when some did not (<see cref="RunsWithUnknownUsage"/>).
/// </summary>
public sealed record PipelineCost(
    string Total, decimal CostUsd, long InputTokens, long OutputTokens, long CacheTokens, int RunsWithoutCost, string Note,
    IReadOnlyList<PipelineCostRow> Rows, int RunsWithUnknownUsage = 0, long TotalTokens = 0, string? Tokens = null,
    IReadOnlyList<PipelineSliceCost>? Slices = null);

/// <summary>
/// The model one agent role used in the task's latest run, read from the <c>model</c> field of runs.jsonl.
/// <see cref="Stage"/> is the stepper stage it belongs to; <see cref="Model"/> is "default" when the field is missing.
/// </summary>
public sealed record PipelineStageModel(string Stage, string Role, string Model);

/// <summary>What the detail panel loads for the selected task: the log by stage, the cost, the live sub-steps, the models the runs used and the questions.</summary>
public sealed record PipelineRunSteps(IReadOnlyList<PipelineLogGroup> Log, PipelineCost Cost, IReadOnlyList<PipelineStage> Stages, bool Live,
    IReadOnlyList<PipelineStageModel>? Models = null, IReadOnlyList<TaskQuestion>? Questions = null, int Regressions = 0,
    IReadOnlyList<PipelineSlowStep>? SlowSteps = null);

/// <summary>A gate step that took over twice the median of the project's earlier runs (task 1189): the step, its time, the median and the machine at that moment.</summary>
public sealed record PipelineSlowStep(string Step, string Time, string Median, string Machine, string At);

/// <summary>Builds the log by stage and the Cost block from the stored steps of a task's run (D-030, task 366).</summary>
public static class PipelineRunView
{
    public const string CostNote = "API-price equivalent from the agent CLI, not a bill (the project runs on a subscription).";

    /// <summary>The log stage of a role. The master has none of its own: it joins the stage before it.</summary>
    public static string? StageOf(string role) => PipelineDisplaySteps.NameFor(role);

    /// <summary>
    /// Steps in time order; consecutive steps of one stage make one group, so a second attempt starts new groups and the
    /// newest stage is last. A step that ended without success is a problem line; a skipped one is not; a running step has no end yet.
    /// </summary>
    public static IReadOnlyList<PipelineLogGroup> LogOf(IReadOnlyList<AgentRunRecord> runs, IReadOnlyDictionary<long, string>? logDirs = null,
        Autopilot.Core.Pool.PoolPause? pause = null, TimeZoneInfo? zone = null, string? runFolder = null)
    {
        var groups = new List<(string Stage, List<AgentRunRecord> Runs)>();
        foreach (var run in runs.OrderBy(r => r.StartedAt).ThenBy(r => r.Id))
        {
            var stage = StageOf(run.Role) ?? (groups.Count > 0 ? groups[^1].Stage : PipelineDisplaySteps.NameOf(PipelineDisplaySteps.Intake)!);
            if (groups.Count == 0 || groups[^1].Stage != stage)
            {
                groups.Add((stage, []));
            }

            groups[^1].Runs.Add(run);
        }

        return groups.Select(g =>
        {
            var to = g.Runs.Any(r => r.Running) ? null : g.Runs.Max(r => r.EndedAt);
            return new PipelineLogGroup(g.Stage, Stamp(g.Runs[0].StartedAt), to is { } end ? Stamp(end) : null, g.Runs.Select(r => Line(r, logDirs is not null && logDirs.TryGetValue(r.Id, out var dir) ? dir : null, pause, zone ?? TimeZoneInfo.Local, runFolder)).ToList());
        }).ToList();
    }

    public static PipelineCost CostOf(IReadOnlyList<AgentRunRecord> runs)
    {
        var ordered = runs.OrderBy(r => r.StartedAt).ThenBy(r => r.Id).ToList();
        var totals = AgentRunStore.Total(ordered);
        var anyCost = ordered.Any(r => r.CostUsd is not null);
        return new PipelineCost(
            anyCost ? FormatCost(totals.CostUsd) : "n/a",
            totals.CostUsd,
            totals.Usage.InputTokens,
            totals.Usage.OutputTokens,
            totals.Usage.CacheReadInputTokens + totals.Usage.CacheCreationInputTokens,
            totals.RunsWithoutCost,
            CostNote,
            ordered.Select(r => new PipelineCostRow(r.Name, Stamp(r.StartedAt), r.CostUsd, r.Running ? "running" : FormatCost(r.CostUsd),
                r.Usage.InputTokens, r.Usage.OutputTokens, r.Usage.CacheReadInputTokens, r.Usage.CacheCreationInputTokens, r.Running,
                r.UsageKnown, StepTokens(r), r.ContextTokens, StepContext(r), r.Slice)).ToList(),
            totals.RunsWithUnknownUsage,
            TokenCount(totals.Usage),
            TokensText(totals, ordered),
            [.. AgentRunStore.SliceTotals(ordered).Select(s => SliceOf(s, ordered))]);
    }

    private static long TokenCount(TokenUsage u) => u.InputTokens + u.OutputTokens + u.CacheReadInputTokens + u.CacheCreationInputTokens;

    private static string Count(long n) => n.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>The tokens of one step: null for a running or harness step, "unknown" when the agent reported none, never 0 for that.</summary>
    private static string? StepTokens(AgentRunRecord r) =>
        r.Running || r.Skipped || AgentRunRoles.IsHarnessStep(r.Role) ? null : r.UsageKnown ? Count(TokenCount(r.Usage)) + " tokens" : "unknown";

    private static string? StepContext(AgentRunRecord r) =>
        r.Running || r.Skipped || AgentRunRoles.IsHarnessStep(r.Role) ? null : r.ContextTokens is { } c ? Count(c) : "unknown";

    /// <summary>
    /// A token total as text. "unknown" when steps ran but none reported usage; with some unknown steps the known sum says it is
    /// incomplete, so a partial total never passes as the whole.
    /// </summary>
    private static string TokensText(AgentRunTotals totals, IEnumerable<AgentRunRecord> runs)
    {
        var agentSteps = runs.Count(r => !r.Running && !r.Skipped && !AgentRunRoles.IsHarnessStep(r.Role));
        if (totals.RunsWithUnknownUsage > 0 && totals.RunsWithUnknownUsage == agentSteps)
        {
            return "unknown";
        }

        var text = Count(TokenCount(totals.Usage)) + " tokens";
        return totals.RunsWithUnknownUsage > 0
            ? $"{text}, incomplete: {totals.RunsWithUnknownUsage} step{(totals.RunsWithUnknownUsage == 1 ? string.Empty : "s")} unknown"
            : text;
    }

    private static PipelineSliceCost SliceOf(AgentSliceTotals s, IReadOnlyList<AgentRunRecord> all) =>
        new(s.Slice, $"Slice {s.Slice}", s.Totals.Usage.InputTokens, s.Totals.Usage.OutputTokens,
            s.Totals.Usage.CacheReadInputTokens + s.Totals.Usage.CacheCreationInputTokens, TokenCount(s.Totals.Usage), s.Totals.RunsWithUnknownUsage,
            TokensText(s.Totals, all.Where(r => r.Slice == s.Slice)), s.MaxContextTokens, s.MaxContextTokens is { } c ? Count(c) : "unknown");

    /// <summary>The log, the cost and the live chips of a task, from the store and the task's pool slot (null when none runs).</summary>
    public static PipelineRunSteps For(AgentRunStore store, string taskId, Autopilot.Core.Pool.PoolSlot? slot = null, string? runsLog = null, string? runFolder = null,
        Autopilot.Core.Pool.PoolPause? pause = null, PipelineShape? shape = null, bool byPool = false, bool? specApplies = null,
        IReadOnlyList<string>? labels = null, IReadOnlyList<Autopilot.Core.Tasks.TaskHistoryEntry>? taskHistory = null, bool verifyDue = false, TaskRunView? taskRun = null)
    {
        var runs = store.ForTask(taskId);
        // ADR 0202: the chips are those of the task's current run; the log and the cost keep every step.
        var stages = PipelineLiveSteps.StagesOf(TaskOperations.OfCurrentRun(runs, taskRun), slot, labels, verifyDue, shape: shape, byPool: byPool, specApplies: specApplies,
            gateChecks: runFolder is null ? null : Autopilot.Core.Facts.GateCheckLog.Read(runFolder),
            gateRunning: runFolder is null ? null : Autopilot.Core.Facts.GateCheckLog.ReadRunning(runFolder), history: taskHistory);
        var logDirs = runFolder is null ? null : StepLogs.Map(runFolder, taskId, runs);
        return new PipelineRunSteps(LogOf(runs, logDirs, pause, runFolder: runFolder), CostOf(runs), stages, PipelineLiveSteps.IsLive(stages), runsLog is null ? [] : ModelsOf(runsLog),
            SlowSteps: runFolder is null ? [] : [.. Autopilot.Core.Facts.SlowStepWatch.Read(runFolder).Select(s => new PipelineSlowStep(
                $"{s.Label} {s.Step}", Autopilot.Core.Facts.SlowStepWatch.Text(s.Seconds), Autopilot.Core.Facts.SlowStepWatch.Text(s.MedianSeconds), s.Machine, Stamp(s.At)))]);
    }

    public const string DefaultModel = "default";

    /// <summary>
    /// The model of each agent role in a runs.jsonl file, the last line of a role winning, in stepper stages (triage in
    /// Intake, implementer and reviewer in Build). A missing or empty <c>model</c> reads "default"; a file that does
    /// not exist and lines that cannot be read give nothing.
    /// </summary>
    public static IReadOnlyList<PipelineStageModel> ModelsOf(string runsLog)
    {
        if (!File.Exists(runsLog))
        {
            return [];
        }

        var byRole = new Dictionary<string, string>(StringComparer.Ordinal);
        var order = new List<string>();
        string[] lines;
        try
        {
            lines = File.ReadAllLines(runsLog);
        }
        catch (IOException)
        {
            return [];
        }

        foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object
                    || !root.TryGetProperty("role", out var r) || r.ValueKind != System.Text.Json.JsonValueKind.String || r.GetString() is not { Length: > 0 } role)
                {
                    continue;
                }

                var model = root.TryGetProperty("model", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String && m.GetString() is { Length: > 0 } s ? s : DefaultModel;
                if (!byRole.ContainsKey(role))
                {
                    order.Add(role);
                }

                byRole[role] = model;
            }
            catch (System.Text.Json.JsonException)
            {
                // A broken line is skipped.
            }
        }

        return [.. order.Select(role => new PipelineStageModel(PipelineDisplaySteps.NameFor(role) ?? PipelineDisplaySteps.NameOf(PipelineDisplaySteps.Build)!, role, byRole[role]))];
    }

    /// <summary>The chips of the stepper; see <see cref="PipelineLiveSteps.StagesOf"/>.</summary>
    public static IReadOnlyList<PipelineStage> StagesOf(IReadOnlyList<AgentRunRecord> runs, Autopilot.Core.Pool.PoolSlot? slot) =>
        PipelineLiveSteps.StagesOf(runs, slot);

    /// <summary>The one cost format: dollars with two decimals, "&lt;$0.01" below a cent, "n/a" when unknown.</summary>
    public static string FormatCost(decimal? cost) => cost switch
    {
        null => "n/a",
        <= 0m => "$0.00",
        < 0.01m => "<$0.01",
        { } c => "$" + c.ToString("0.00", CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// When the limit that ended a step resets: the time in its message, else the retry time of the usage limit pause
    /// the pool set when the step ended. Null when neither is known.
    /// </summary>
    private static DateTimeOffset? ResetOf(AgentRunRecord run, Autopilot.Core.Pool.PoolPause? pause, TimeZoneInfo zone)
    {
        var ended = run.EndedAt ?? run.StartedAt;
        return Autopilot.Core.Evals.UsageLimit.ResetTimeAt(run.Error, ended, zone)
            ?? (pause is { IsUsageLimit: true } && pause.CreatedAt >= run.StartedAt && pause.CreatedAt <= ended.AddMinutes(5) ? pause.RetryAt : null);
    }

    private static PipelineLogLine Line(AgentRunRecord run, string? logDir, Autopilot.Core.Pool.PoolPause? pause, TimeZoneInfo zone, string? runFolder = null)
    {
        var paused = run.StoppedByUsageLimit;
        var state = run.Running ? "running" : run.Stopped ? DotState.Stopped : run.Skipped ? DotState.Skipped : run.Succeeded == true ? "done" : paused ? DotState.Paused : "failed";
        var parts = new List<string>();
        if (paused)
        {
            parts.Add(Autopilot.Core.Evals.UsageLimit.PausedText(ResetOf(run, pause, zone), zone));
        }

        if (run.Stopped)
        {
            parts.Add(run.Details ?? DotState.Stopped);
        }

        if (run.EndedAt is { } end && !run.Skipped)
        {
            parts.Add(Duration(end - run.StartedAt));
        }

        if (!AgentRunRoles.IsHarnessStep(run.Role) && !run.Running && !run.Skipped)
        {
            parts.Add(run.UsageKnown ? Count(TokenCount(run.Usage)) + " tokens" : "tokens unknown");
            parts.Add(FormatCost(run.CostUsd));
        }

        if (run.SignIn is { Length: > 0 } signIn)
        {
            parts.Add($"sign-in {signIn}");
        }

        // The project's MCP servers and tools the run was given (ADR 0174), from its run folder.
        if (runFolder is not null && logDir is not null
            && Autopilot.Core.Mcp.ProjectMcpAccess.Summary(Path.Combine(runFolder, Path.GetFileName(logDir))) is { } mcp)
        {
            parts.Add(mcp);
        }

        if (!paused && !string.IsNullOrWhiteSpace(run.Error))
        {
            parts.Add(run.Error!.Length > 300 ? run.Error[..300] + "…" : run.Error);
        }

        return new PipelineLogLine(Stamp(run.StartedAt), run.Name, run.Attempt is { } a ? $"attempt {a}" : null, state,
            parts.Count > 0 ? string.Join(" · ", parts) : null, Problem: state == "failed", LogDir: logDir);
    }

    private static string Duration(TimeSpan span) =>
        span.TotalMinutes >= 1 ? $"{(int)Math.Round(span.TotalMinutes)} min" : $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))} s";

    private static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
}
