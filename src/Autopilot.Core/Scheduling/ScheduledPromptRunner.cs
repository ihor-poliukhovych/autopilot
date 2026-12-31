using System.Globalization;
using System.Text;
using Autopilot.Core.Config;

namespace Autopilot.Core.Scheduling;

/// <summary>What one <c>schedule run</c> did. <see cref="Line"/> is the one line the command prints.</summary>
public sealed record PromptRunOutcome(bool AlreadyRunning, PromptRun? Run, string Line)
{
    /// <summary>True when the run ended as done.</summary>
    public bool Succeeded => Run is { State: PromptRunStates.Done };

    /// <summary>A scheduled start on a day the repeat does not include: nothing ran.</summary>
    public bool NotDue { get; init; }

    /// <summary>The once-only key was used before: this planned time or event already ran, so nothing ran now.</summary>
    public bool AlreadyRan { get; init; }
}

/// <summary>What a built-in automation did: whether it worked, the report (its first line is the summary) and what its agent runs cost.</summary>
public sealed record BuiltInResult(bool Succeeded, string Summary, decimal? CostUsd = null);

/// <summary>
/// Runs a prompt schedule once: one headless agent run in the project's repository folder (no worktree, no gate, no
/// merge, no PR). The prompt goes in unchanged. The run is stored with its state, summary, cost and log path.
/// </summary>
public sealed class ScheduledPromptRunner(
    PromptScheduleStore store,
    IAgentRunner agent,
    string repositoryFolder,
    string runsFolder,
    IReadOnlyList<string>? allowedCommands = null,
    TimeProvider? clock = null,
    Func<PromptSchedule, TimeSpan>? timeLimit = null,
    PromptScheduleJobs? jobs = null,
    string? buildFolder = null,
    string? projectKey = null,
    string? workspaceRoot = null,
    IReadOnlyList<string>? readOnlyFolders = null,
    Func<PromptSchedule, CancellationToken, Task<BuiltInResult>>? builtIn = null,
    IReadOnlyList<McpServerAccess>? projectMcp = null,
    IReadOnlyList<string>? allowedUrlHosts = null,
    string? knowledgeFolder = null,
    string? dataFolder = null,
    string? apiKeyVariable = null)
{
    /// <summary>
    /// The Autopilot commands a scheduled run may use (D-073, extended): reads, a task comment, closing merged tasks and the
    /// GitHub intake. Nothing that starts a pool, merges, deletes or changes settings. <c>--project</c> is added per run.
    /// </summary>
    public static IReadOnlyList<string> CliCommands { get; } =
    [
        "autopilot task list",
        "autopilot task show",
        "autopilot task comment",
        "autopilot task close-merged",
        "autopilot list",
        "autopilot pool status",
        "autopilot runs",
        "autopilot intake github",
        "autopilot stats",
        "autopilot pool decisions",
        "autopilot pool parked",
    ];

    /// <summary>The label of the tasks the process review writes, and the only label a scheduled run may add or move.</summary>
    public const string ProcessImprovementLabel = "process-improvement";

    /// <summary>
    /// Commands with an option fixed in the allowed line (ADR 0057): <c>task add</c> always carries the label, and
    /// <c>pool add</c> and <c>pool move</c> refuse a task without it (<c>--require-label</c>).
    /// </summary>
    public static IReadOnlyList<string> LabelledCliCommands { get; } =
    [
        $"autopilot task add --label {ProcessImprovementLabel}",
        $"autopilot pool add --require-label {ProcessImprovementLabel}",
        $"autopilot pool move --require-label {ProcessImprovementLabel}",
    ];

    /// <summary>
    /// The allowed lines for one project: each command with <c>--project &lt;key&gt;</c> fixed, and the labelled commands with
    /// the project and then their fixed label option.
    /// </summary>
    public static IReadOnlyList<string> CliCommandsFor(string projectKey) =>
    [
        .. CliCommands.Select(c => $"{c} --project {projectKey}"),
        .. LabelledCliCommands.Select(c => InsertProject(c, projectKey)),
    ];

    // "autopilot task add --label x" becomes "autopilot task add --project <key> --label x".
    private static string InsertProject(string line, string projectKey)
    {
        var at = line.IndexOf(" --", StringComparison.Ordinal);
        return $"{line[..at]} --project {projectKey}{line[at..]}";
    }

    /// <summary>The tools of a scheduled run. The path guard keeps the file tools inside the repository folder.</summary>
    public static IReadOnlyList<string> Tools { get; } = ["Read", "Grep", "Glob", "Bash", "Write", "Edit", "Skill"];

    /// <summary>Shell commands every scheduled run may use, on top of the project's own.</summary>
    public static IReadOnlyList<string> BaseCommands { get; } = ["git status", "git diff", "git log"];

    public const int MaxToolCalls = 200;

    /// <summary>The most tasks one scheduled run may add with <c>task add</c>; the hook denies the next one.</summary>
    public const int MaxTaskAdds = 3;

    /// <summary>How long after its start a "running" row is believed dead: the time limit plus this.</summary>
    public static readonly TimeSpan StaleGrace = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// The once-only key of a run: an event's id, or the planned time of a once-only automation started by the scheduler.
    /// Null for every other run (a repeating schedule, or Run now).
    /// </summary>
    public static string? OnceKeyOf(PromptSchedule schedule, bool scheduled, ScheduleEvent? evt) =>
        evt is not null ? ScheduleTicker.KeyOf(evt) : scheduled && schedule.IsOnce ? $"once:{schedule.Id}@{schedule.Date} {schedule.At}" : null;

    /// <summary>What goes above the prompt: the event's facts, or the why and next step of a once-only automation.</summary>
    public static string Preface(PromptSchedule schedule, ScheduleEvent? evt)
    {
        var parts = new List<string>();
        if (evt is not null)
        {
            parts.Add(evt.Facts());
        }

        if (schedule.Why is not null || schedule.NextStep is not null)
        {
            parts.Add((schedule.Why is null ? string.Empty : $"Why: {schedule.Why}\n") + (schedule.NextStep is null ? string.Empty : $"Next step: {schedule.NextStep}"));
        }

        return parts.Count == 0 ? string.Empty : string.Join("\n\n", parts).TrimEnd() + "\n\n---\n\n";
    }

    public async Task<PromptRunOutcome> RunAsync(PromptSchedule schedule, bool scheduled, CancellationToken ct, ScheduleEvent? evt = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (scheduled && evt is null && !PromptScheduleJobs.RunsOn(schedule, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone).DateTime)))
        {
            return new PromptRunOutcome(false, null, $"{schedule.Id} is not due today") { NotDue = true };
        }

        var limit = timeLimit?.Invoke(schedule) ?? TimeSpan.FromMinutes(schedule.TimeLimitMinutes);
        var onceKey = OnceKeyOf(schedule, scheduled, evt);
        var run = store.TryStartRun(schedule.Id, scheduled, limit + StaleGrace, onceKey);
        if (run is null)
        {
            if (onceKey is not null && store.OnceKeyUsed(schedule.Id, onceKey))
            {
                return new PromptRunOutcome(false, null, $"{schedule.Id} already ran for {onceKey}") { AlreadyRan = true };
            }

            // An interval prompt schedule starts often: a start that overlaps the previous run is recorded as skipped.
            if (scheduled && schedule.EveryMinutes is not null && !schedule.IsBuiltIn)
            {
                store.RecordSkipped(schedule.Id, "Skipped: the previous run was still running.");
            }

            return new PromptRunOutcome(true, null, $"{schedule.Id} already running");
        }

        var folder = Path.Combine(runsFolder, schedule.Id, run.Id.ToString(CultureInfo.InvariantCulture));
        var logPath = Path.Combine(folder, "run.log");
        string state;
        string summary;
        decimal? cost = null;
        string detail;
        var notes = new List<string>();
        try
        {
            Directory.CreateDirectory(folder);
            store.SetLogPath(run.Id, logPath);
            var request = schedule.IsBuiltIn ? null! : Request(schedule, folder, Preface(schedule, evt), notes, run.Id);

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(limit);
            try
            {
                var result = schedule.IsBuiltIn ? await RunBuiltInAsync(schedule, timer.Token).ConfigureAwait(false) : await agent.RunAsync(request, timer.Token).ConfigureAwait(false);
                if (!result.Succeeded && timer.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // The runner may turn the cancellation into a failed result instead of throwing: the timer still fired.
                    state = PromptRunStates.Stopped;
                    summary = TimeLimitText(schedule);
                    detail = $"{summary}{Environment.NewLine}{result.Error}{Environment.NewLine}{result.ResultText}";
                    cost = result.CostUsd;
                }
                else
                {
                    state = result.Succeeded ? PromptRunStates.Done : PromptRunStates.Failed;
                    summary = result.Succeeded ? result.ResultText : (string.IsNullOrWhiteSpace(result.Error) ? result.ResultText : result.Error);
                    cost = result.CostUsd;
                    detail = result.Succeeded ? result.ResultText : $"{result.Error}{Environment.NewLine}{result.ResultText}";
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                state = PromptRunStates.Stopped;
                summary = TimeLimitText(schedule);
                detail = summary;
            }
        }
        catch (OperationCanceledException)
        {
            Finish(run, schedule, PromptRunStates.Failed, "Cancelled before it finished.", null, logPath, "Cancelled before it finished.");
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            state = PromptRunStates.Failed;
            summary = $"The run failed: {ex.Message}";
            detail = summary;
        }

        var finished = Finish(run, schedule, state, summary, cost, logPath, string.Join(Environment.NewLine, notes.Append(detail)));
        await TurnOffOnceAsync(schedule, scheduled, evt).ConfigureAwait(false);
        return new PromptRunOutcome(false, finished, Describe(schedule, finished));
    }

    /// <summary>Runs the code of a built-in automation and shapes its answer like an agent run, so the run row is stored the same way.</summary>
    private async Task<AgentRunResult> RunBuiltInAsync(PromptSchedule schedule, CancellationToken ct)
    {
        if (builtIn is null)
        {
            return new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, $"The built-in automation {schedule.Kind} cannot run here.");
        }

        var result = await builtIn(schedule, ct).ConfigureAwait(false);
        return new AgentRunResult(result.Succeeded, result.Summary, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, result.Succeeded ? null : result.Summary, result.CostUsd);
    }

    /// <summary>A once-only automation that the scheduler started turns itself off, whatever the run's result, and its job goes.</summary>
    private async Task TurnOffOnceAsync(PromptSchedule schedule, bool scheduled, ScheduleEvent? evt)
    {
        if (!scheduled || evt is not null || !schedule.IsOnce)
        {
            return;
        }

        store.MarkOnceDone(schedule.Id);
        if (jobs is not null)
        {
            await jobs.RemoveAsync(schedule.Id, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string TimeLimitText(PromptSchedule schedule) => $"Stopped: the time limit of {schedule.TimeLimitMinutes} min was reached.";

    /// <summary>The line <c>schedule run</c> prints: <c>hello done in 3 min, $0.42: Hello.</c></summary>
    public static string Describe(PromptSchedule schedule, PromptRun run)
    {
        var minutes = Math.Max(1, (int)Math.Round(((run.FinishedAt ?? run.StartedAt) - run.StartedAt).TotalMinutes, MidpointRounding.AwayFromZero));
        var cost = run.CostUsd is { } c ? "$" + c.ToString("0.00", CultureInfo.InvariantCulture) : "no cost reported";
        return $"{schedule.Id} {run.State} in {minutes} min, {cost}: {PromptRunRules.FirstLine(run.Summary)}";
    }

    private PromptRun Finish(PromptRun run, PromptSchedule schedule, string state, string summary, decimal? cost, string logPath, string detail)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.WriteAllText(logPath, $"# {schedule.Name} ({schedule.Id}), run {run.Id}, {state}{Environment.NewLine}{Environment.NewLine}{detail}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The row still says what happened; the log is a convenience.
        }

        return store.FinishRun(run.Id, state, summary, cost);
    }

    private AgentRunRequest Request(PromptSchedule schedule, string folder, string preface, List<string> notes, long runId)
    {
        var hasCli = !string.IsNullOrWhiteSpace(buildFolder) && !string.IsNullOrWhiteSpace(projectKey) && !string.IsNullOrWhiteSpace(workspaceRoot);
        var commands = BaseCommands.Concat(allowedCommands ?? []).Concat(schedule.AllowedCommands).Concat(hasCli ? CliCommandsFor(projectKey!) : []).Distinct(StringComparer.Ordinal).ToList();
        // ADR 0280: a picked server that the mcp setting also lists is taken as that setting takes it (the project's own file wins, and
        // a broken one gives no server); any other picked server comes from the repository's file, as before.
        var listed = (projectMcp ?? []).Select(m => m.Server).ToHashSet(StringComparer.Ordinal);
        var picked = Mcp.ProjectMcpFiles.Find(repositoryFolder, dataFolder, [.. schedule.McpServers.Where(listed.Contains)]);
        var others = Mcp.ProjectMcpFiles.Find(repositoryFolder, null, [.. schedule.McpServers.Where(s => !listed.Contains(s))]);
        var servers = new Dictionary<string, McpServerSpec>(others.Servers, StringComparer.Ordinal);
        foreach (var (name, spec) in picked.Servers)
        {
            servers[name] = spec;
        }

        var tools = Tools.Concat(servers.Keys.Select(name => $"mcp__{name}")).ToList();

        // Web tools only when the schedule asks for them (ADR 0224); WebFetch also carries its host list into the policy.
        if (schedule.WebFetch)
        {
            tools.Add("WebFetch");
        }

        if (schedule.WebSearch)
        {
            tools.Add("WebSearch");
        }

        // The project's mcp setting (ADR 0174) adds only the tools it lists for "schedule", by name. A server picked on the schedule
        // keeps the whole server, as before.
        // ADR 0282: a listed server is told the step, the run and the project; a scheduled run has no task.
        var project = Mcp.ProjectMcpAccess.Resolve(projectMcp, "schedule", repositoryFolder, dataFolder: dataFolder)
            .WithContext(new Mcp.McpRunContext(null, null, "schedule", runId.ToString(CultureInfo.InvariantCulture), projectKey));
        if (project.Servers.Count > 0)
        {
            foreach (var (name, spec) in project.Servers)
            {
                servers[name] = spec;
            }

            tools.AddRange(project.Tools.Where(t => !tools.Contains(t, StringComparer.Ordinal)));
        }

        var problems = (picked.Problems ?? new Dictionary<string, string>()).Concat(others.Problems ?? new Dictionary<string, string>())
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        foreach (var name in problems.Keys.Concat(project.Problems?.Keys ?? []).Distinct(StringComparer.Ordinal))
        {
            notes.Add($"MCP server \"{name}\" is left out: {(problems.TryGetValue(name, out var why) ? why : project.Problems![name])}");
        }

        // What the run was given goes to its own folder, next to its log.
        project.Write(Path.Combine(folder, "agent"), "schedule");
        var role = new RoleConfig { MaxToolCalls = MaxToolCalls, AllowedTools = tools, AllowedCommands = commands };

        // The path guard takes a read-only folder only as a full path, so the run is told those paths here.
        if (hasCli && readOnlyFolders is { Count: > 0 })
        {
            var header = "Read-only folders you may Read, Grep and Glob (use these full paths; you cannot write there):\n"
                + string.Join("\n", readOnlyFolders.Select(f => $"- {f}")) + "\n";
            // `pool run` leaves a copy of its report in the out folder; the workspace folder itself stays unreadable.
            foreach (var outDir in readOnlyFolders.Where(f => string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(f)), "out", StringComparison.Ordinal)))
            {
                header += $"The last pool run report (a copy of POOL-REPORT.md): {Path.Combine(outDir, Pool.PoolRunner.ReportFileName)}\n";
            }

            preface = header
                + "\nA search of these folders needs a filter that cannot match a run's mcp.json: give Grep a glob, and Glob a pattern, "
                + "whose last part is a plain file name, \"*.ext\" or \"*.{ext,ext}\" (never json), after folders that are plain names, \"*\" or \"**\", "
                + "such as \"*.log\", \"**/*.md\" or \"**/*.{md,jsonl}\". Any other shape, such as \"run-*.log\", is refused."
                + "\n\n---\n\n" + preface;
        }

        // The run folder is in the workspace, outside the repository, so the agent cannot change its own policy.
        // The path guard allows the repository folder ("**" is all of it) and the schedule's extra write folders; the picked
        // MCP servers are written to the run's mcp.json and their tools are allowed; any other mcp__ tool is denied.
        return new AgentRunRequest(
            AgentRole.Implementer,
            repositoryFolder,
            string.Empty,
            preface + schedule.Prompt,
            role,
            ["**"],
            null,
            Path.Combine(folder, "agent"),
            McpServers: servers.Count == 0 ? null : servers,
            Model: schedule.Model,
            ExtraFolders: schedule.ExtraWriteFolders.Count == 0 ? null : schedule.ExtraWriteFolders,
            ReadOnlyFolders: hasCli && readOnlyFolders is { Count: > 0 } ? readOnlyFolders : null,
            Environment: hasCli ? new AgentEnvironment(buildFolder, Path.Combine(buildFolder!, OperatingSystem.IsWindows() ? "autopilot.exe" : "autopilot"), workspaceRoot) : null,
            CommandLimits: hasCli ? Policy.CommandLimits.For(projectKey!, MaxTaskAdds) : null,
            AllowedUrlHosts: allowedUrlHosts,
            WebFetchHosts: schedule.WebFetch ? schedule.WebHosts : null,
            KnowledgeFolder: knowledgeFolder,
            RunConfigFolders: readOnlyFolders,
            PassEnvironment: PassedNames(schedule, apiKeyVariable));
    }

    /// <summary>
    /// The names this run's agent gets on top of the project's: none for an event trigger (it may not have the setting) and
    /// never the project's <c>apiKeyVariable</c> (ADR 0334). Null when nothing is left.
    /// </summary>
    internal static IReadOnlyList<string>? PassedNames(PromptSchedule schedule, string? apiKeyVariable)
    {
        if (schedule.EventKind is not null)
        {
            return null;
        }

        var names = schedule.PassEnvironment
            .Where(n => !string.Equals(n, apiKeyVariable?.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        return names.Count == 0 ? null : names;
    }

    /// <summary>
    /// The stdio servers named in <paramref name="names"/>, read from the repository's <c>.mcp.json</c> (the file the workspace
    /// offers on the Automations page). A name the file does not have, or a server that is not a command, is left out.
    /// </summary>
    public static IReadOnlyDictionary<string, McpServerSpec> McpServersOf(string repositoryFolder, IReadOnlyList<string> names)
        => Mcp.ProjectMcpFiles.Read(Path.Combine(repositoryFolder, Mcp.ProjectMcpFiles.FileName), names);
}
