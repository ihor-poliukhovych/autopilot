using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Review;

using Autopilot.Core.Git;

namespace Autopilot.Core.Pool;

/// <summary>The kinds of task signal (ADR 0054).</summary>
public static class TaskSignalKinds
{
    /// <summary>The same reviewer or gate finding is open for the second time on a head that did not change.</summary>
    public const string SameFinding = "same-finding";

    /// <summary>The gate is next, or runs, while the reviewer's last verdict for the head is not Approve.</summary>
    public const string GateWithoutApprove = "gate-without-approve";

    /// <summary>No new commit on the task branch for <c>pool.taskSignalNoCommitHours</c> while the task runs.</summary>
    public const string NoCommit = "no-commit";

    /// <summary>More than half of the task's run or hour budget is used and no gate has passed.</summary>
    public const string BudgetHalf = "budget-half";

    /// <summary>The open pull request of a published task conflicts with main and the task waits for a rebuild (ADR 0227).</summary>
    public const string PrConflict = "pr-conflict";

    /// <summary>A required check of the open pull request of a published task failed and the task waits for a run in the same branch (ADR 0251).</summary>
    public const string CiFailure = "ci-failure";

    /// <summary>The head of a published pull request with auto-merge on is not the commit the decision was made for (ADR 0289).</summary>
    public const string AutoMergeHeadMoved = "auto-merge-head-moved";

    /// <summary>Auto-merge of a published pull request should be off and could not be switched off (ADR 0289).</summary>
    public const string AutoMergeStillOn = "auto-merge-still-on";

    /// <summary>
    /// Switching auto-merge off failed, and the pull request is no longer open (or left the listing): it may have been merged
    /// (ADR 0306).
    /// </summary>
    public const string AutoMergeNotSwitchedOff = "auto-merge-not-switched-off";

    /// <summary>
    /// The decision on auto-merge of a publish could not be stored, so the guard does not know it (ADR 0311).
    /// </summary>
    public const string AutoMergeNotStored = "auto-merge-not-stored";

    public static IReadOnlyList<string> All { get; } = [SameFinding, GateWithoutApprove, NoCommit, BudgetHalf, PrConflict, CiFailure, AutoMergeHeadMoved, AutoMergeStillOn, AutoMergeNotSwitchedOff, AutoMergeNotStored];

    /// <summary>The signals of the auto-merge guard and the publisher: about published tasks, each one on its own.</summary>
    public static bool IsAutoMerge(string kind) => kind is AutoMergeHeadMoved or AutoMergeStillOn or AutoMergeNotSwitchedOff or AutoMergeNotStored;

    /// <summary>
    /// The verdict of a kind. Only a repeated finding on an unchanged head is a problem, which the pool master acts on:
    /// another round would repeat it. The other kinds are warnings: they are written and shown, and nothing acts on them.
    /// </summary>
    public static string VerdictOf(string kind) => kind == SameFinding ? SelfCheckVerdicts.Problem : SelfCheckVerdicts.Warning;

    /// <summary>What a kind means in words, for the Inbox title. An unknown kind is its own words.</summary>
    public static string Words(string kind) => kind switch
    {
        SameFinding => "the same finding is open again on an unchanged head",
        GateWithoutApprove => "the gate started without an approve of the reviewer",
        NoCommit => "no new commit for hours",
        BudgetHalf => "more than half of the budget is used and no gate passed",
        PrConflict => "its pull request conflicts with main, waiting for a rebuild",
        CiFailure => "the CI of its pull request failed, waiting for a fix in the same branch",
        AutoMergeHeadMoved => "auto-merge was switched off for a commit nobody decided on",
        AutoMergeStillOn => "auto-merge is still on for a commit nobody decided on, switching it off failed",
        AutoMergeNotSwitchedOff => "switching auto-merge off failed and the pull request is no longer open, check what was merged",
        AutoMergeNotStored => "the auto-merge decision of the publish could not be stored, check auto-merge of its pull request",
        _ => kind,
    };
}

/// <summary>
/// What the self-check noticed about one running task: the kind, the verdict, the branch head it was seen on (null
/// while the implementer has not finished a change), the facts and the files a reader can check them in.
/// </summary>
public sealed record TaskSignal(string TaskId, string Kind, string Verdict, string? Head, IReadOnlyList<string> Facts, IReadOnlyList<string> Evidence, DateTimeOffset At)
{
    private static readonly JsonSerializerOptions Json = SharedFormats.WebJson;

    private sealed record Stored(string Kind, string Verdict, string? Head, IReadOnlyList<string>? Facts, IReadOnlyList<string>? Evidence);

    /// <summary>The facts as one line.</summary>
    public string Summary => string.Join("; ", Facts);

    /// <summary>"Task &lt;id&gt;: same-finding (problem). facts." for a list or a log.</summary>
    public string Line => $"Task {TaskId}: {Kind} ({Verdict}). {Summary}.";

    /// <summary>The head as a reader sees it: twelve characters, or "no head yet".</summary>
    public string ShortHead => Head is { Length: > 0 } head ? head[..Math.Min(12, head.Length)] : "no head yet";

    /// <summary>The detail of the pool event: one JSON object without the task id and the time, which the event carries.</summary>
    public string ToDetail() => JsonSerializer.Serialize(new Stored(Kind, Verdict, Head, Facts, Evidence), Json);

    /// <summary>Reads a <see cref="PoolRunEvent.TaskSignal"/> event back. Null when it is not one or cannot be read.</summary>
    public static TaskSignal? Parse(PoolRunEventRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Event != PoolRunEvent.TaskSignal || record.TaskId is null || record.Detail is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Stored>(record.Detail, Json) is { Kind: not null, Verdict: not null } stored
                ? new TaskSignal(record.TaskId, stored.Kind, stored.Verdict, stored.Head, stored.Facts ?? [], stored.Evidence ?? [], record.At)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The task signals written since <paramref name="since"/>, oldest first.</summary>
    public static IReadOnlyList<TaskSignal> Since(PoolRunEventStore events, DateTimeOffset since)
    {
        ArgumentNullException.ThrowIfNull(events);
        return [.. events.OfKind(PoolRunEvent.TaskSignal).Where(e => e.At >= since).Select(Parse).OfType<TaskSignal>()];
    }
}

/// <summary>
/// The part of the self-check that looks at single tasks (ADR 0054). For every running task it reads what the run
/// already stored (the checkpoint, <c>review-rounds.json</c>, <c>gate.json</c>, <c>runs.jsonl</c>, the task's budget)
/// and writes a <see cref="PoolRunEvent.TaskSignal"/> event when a task looks stuck. It is plain code: no model call,
/// and it changes no task, branch or setting. One signal is written per task, kind and head.
/// </summary>
public sealed class TaskSignalSensor(PoolStateStore state, PoolRunEventStore events, Func<PoolConfig> config, Func<string, string?> runFolder)
{
    private static readonly JsonSerializerOptions Json = SharedFormats.WebJson;
    private static readonly Regex FileAndLine = new(@"^(?<file>[^\s:]+\.[A-Za-z0-9]+):\d+:", RegexOptions.Compiled, TimeSpan.FromSeconds(2));
    private static readonly Regex Rule = new(@"^\[(?<rule>[^\]]+)\]", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    // What the sensor remembers about a running task between checks. The stored files say what the head is now, not
    // what it was at an earlier round, so the sensor keeps the head it saw, since when, and where that head's records start.
    private sealed class Seen
    {
        public string? Head;
        public DateTimeOffset Since;
        public int FirstRound;
        public int Rounds;
        public DateTime? GateStamp;
        public Dictionary<string, int> GateRules = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, Seen> _seen = new(StringComparer.Ordinal);

    /// <summary>Looks at every running task and writes the new signals. Returns them, oldest first.</summary>
    public IReadOnlyList<TaskSignal> Check(string runId, DateTimeOffset now)
    {
        var settings = config();
        var running = state.Slots().Where(s => s.State == "running").ToList();
        foreach (var gone in _seen.Keys.Except(running.Select(s => s.WorkItemId), StringComparer.Ordinal).ToList())
        {
            _seen.Remove(gone);
        }

        if (running.Count == 0)
        {
            return [];
        }

        var written = events.OfKind(PoolRunEvent.TaskSignal).Select(TaskSignal.Parse).OfType<TaskSignal>()
            .Select(s => Key(s.TaskId, s.Kind, s.Head)).ToHashSet(StringComparer.Ordinal);
        var found = new List<TaskSignal>();
        foreach (var slot in running)
        {
            IReadOnlyList<TaskSignal> signals;
            try
            {
                signals = Look(slot, settings, now);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A file that is being written right now is read at the next check.
                continue;
            }

            foreach (var signal in signals.Where(s => written.Add(Key(s.TaskId, s.Kind, s.Head))))
            {
                events.Append(runId, PoolRunEvent.TaskSignal, now, signal.TaskId, signal.ToDetail());
                found.Add(signal);
            }
        }

        return found;
    }

    private static string Key(string task, string kind, string? head) => $"{task}\n{kind}\n{head}";

    private List<TaskSignal> Look(PoolSlot slot, PoolConfig settings, DateTimeOffset now)
    {
        var id = slot.WorkItemId;
        var folder = runFolder(id);
        var checkpoint = folder is null ? null : Read<RunCheckpoint>(Path.Combine(folder, RunCheckpoint.FileName));
        var rounds = folder is null ? [] : Read<List<ReviewRoundRecord>>(Path.Combine(folder, ReviewRoundHistory.FileName)) ?? [];
        var head = checkpoint?.ImplementedHead;

        var gate = folder is null ? null : ReadGate(Path.Combine(folder, GateReport.FileName));
        // The record of the round under review counts for the head only when it was written since the last look.
        bool CurrentRoundIsLast(int since) =>
            checkpoint is not null && rounds.Count > since && rounds[^1].Round == checkpoint.ReviewRound;

        if (!_seen.TryGetValue(id, out var seen))
        {
            // First look at the task: of the stored rounds only the one under review is known to be on this head, and
            // a gate result that is already there may be about an older head.
            _seen[id] = seen = new Seen { Head = head, Since = slot.Since, FirstRound = rounds.Count - (CurrentRoundIsLast(0) ? 1 : 0), GateStamp = gate?.Stamp };
        }
        else if (!string.Equals(seen.Head, head, StringComparison.Ordinal))
        {
            // A new head: the rounds and gate results so far were about the old one.
            seen.Head = head;
            seen.Since = now;
            seen.FirstRound = rounds.Count - (CurrentRoundIsLast(seen.Rounds) ? 1 : 0);
            seen.GateRules = new(StringComparer.Ordinal);
        }

        seen.Rounds = rounds.Count;

        var evidence = new Evidence(folder);
        var signals = new List<TaskSignal>();
        TaskSignal Signal(string kind, IReadOnlyList<string> facts, params string[] files) =>
            new(id, kind, TaskSignalKinds.VerdictOf(kind), head, [.. facts, .. RunFacts(folder)], evidence.Of(files), now);

        // (a) The same finding twice on this head: from the reviewer's rounds, or from two gate results.
        var onHead = rounds.Skip(Math.Clamp(seen.FirstRound, 0, rounds.Count)).Where(r => r.Verdict != "approve").ToList();
        var repeated = onHead.SelectMany((r, index) => r.Findings.Select(f => (Key: FindingKey(f.Text), Round: index)))
            .GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(f => f.Round).Distinct().Count() >= 2)
            .Select(g => (g.Key, Rounds: g.Select(f => f.Round).Distinct().Count()))
            .ToList();
        if (gate is { } result && seen.GateStamp != result.Stamp)
        {
            seen.GateStamp = result.Stamp;
            if (!result.Passed)
            {
                foreach (var rule in result.Rules.Distinct(StringComparer.Ordinal))
                {
                    seen.GateRules[rule] = seen.GateRules.GetValueOrDefault(rule) + 1;
                }
            }
        }

        var gateRepeated = seen.GateRules.Where(r => r.Value >= 2).Select(r => r.Key).Order(StringComparer.Ordinal).ToList();
        if (head is not null && (repeated.Count > 0 || gateRepeated.Count > 0))
        {
            var facts = new List<string>();
            facts.AddRange(repeated.Select(r => $"the reviewer's finding about {r.Key} is open in {r.Rounds} rounds on the same head {CommitId.Short(head, 12)}"));
            facts.AddRange(gateRepeated.Select(r => $"the gate finding {r} came {seen.GateRules[r]} times on the same head {CommitId.Short(head, 12)}"));
            if (checkpoint?.SelfReview?.Summary is { Length: > 0 } summary)
            {
                facts.Add("the implementer's last self-review says: " + OneLine(summary, 200));
            }

            signals.Add(Signal(TaskSignalKinds.SameFinding, facts, ReviewRoundHistory.FileName, GateReport.FileName, RunCheckpoint.FileName));
        }

        // (b) The reviewer's finished verdict for this head is not Approve, and this head has not passed the gate: the gate is next or runs.
        if (head is not null && checkpoint is { Review.Verdict: not ReviewVerdict.Approve } && !string.Equals(checkpoint.GatedHead, head, StringComparison.Ordinal))
        {
            var started = string.Equals(slot.Stage, PoolStages.Approve, StringComparison.Ordinal);
            signals.Add(Signal(TaskSignalKinds.GateWithoutApprove,
                [$"the reviewer's last verdict for head {CommitId.Short(head, 12)} is request-changes with {checkpoint.Review!.Findings.Count} finding(s)", started ? "the gate has started" : "the gate is next"],
                RunCheckpoint.FileName, ReviewRoundHistory.FileName));
        }

        // (c) No new commit for the configured hours while the task runs.
        var quietHours = Math.Max(settings.TaskSignalNoCommitHours, PoolConfig.MinTaskSignalNoCommitHours);
        var quiet = now - seen.Since - TestSlotWaits(slot, seen.Since, now);
        if (quiet >= TimeSpan.FromHours(quietHours))
        {
            signals.Add(Signal(TaskSignalKinds.NoCommit,
                [head is null ? $"no finished change on the task branch for {Format(quiet)} while the task runs" : $"no new commit after {CommitId.Short(head, 12)} for {Format(quiet)} while the task runs",
                    $"the limit is {quietHours} h", slot.Stage is { Length: > 0 } stage ? $"stage {stage}" : "stage not known"],
                RunCheckpoint.FileName));
        }

        // (d) More than half of the task's budget is used and no gate has passed.
        var use = TaskBudget.Of(state, settings.Budget, id, now);
        var gatePassed = checkpoint?.GatedHead is not null || gate is { Passed: true };
        var runsHalf = use.MaxRuns is { } maxRuns && use.Runs * 2 > maxRuns;
        var hoursHalf = use.MaxHours is { } maxHours && use.FirstRun is { } first && (now - first) > TimeSpan.FromHours(maxHours) / 2;
        if (!gatePassed && (runsHalf || hoursHalf))
        {
            signals.Add(Signal(TaskSignalKinds.BudgetHalf,
                [$"more than half of the task's budget is used ({use.Text})", "no gate has passed"],
                GateReport.FileName, RunCheckpoint.FileName));
        }

        return signals;
    }

    // A wait for a test slot is not the task's time (ADR 0343): the stored waits and the one that goes on now.
    private TimeSpan TestSlotWaits(PoolSlot slot, DateTimeOffset since, DateTimeOffset now) =>
        state.TaskWaits(slot.WorkItemId).Where(w => w.Kind == TaskWaitKinds.Gate && w.StartedAt >= since).Aggregate(TimeSpan.Zero, (sum, w) => sum + w.Waited)
        + (slot.Step is { Name: Facts.GateTestSlots.StepName } wait && wait.Since >= since ? now - wait.Since : TimeSpan.Zero);

    /// <summary>
    /// What makes two findings the same one: the file a reviewer finding names (the text and the line change from
    /// round to round), the rule of a gate finding, or else the start of the text.
    /// </summary>
    public static string FindingKey(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var trimmed = text.Trim();
        if (FileAndLine.Match(trimmed) is { Success: true } file)
        {
            return file.Groups["file"].Value.Replace('\\', '/');
        }

        if (Rule.Match(trimmed) is { Success: true } rule)
        {
            return "[" + rule.Groups["rule"].Value + "]";
        }

        return OneLine(trimmed, 80).ToLowerInvariant();
    }

    private static T? Read<T>(string path) where T : class =>
        File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : null;

    private sealed record GateSeen(bool Passed, IReadOnlyList<string> Rules, DateTime Stamp);

    private static GateSeen? ReadGate(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var root = json.RootElement;
        var passed = root.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String
            && string.Equals(outcome.GetString(), "passed", StringComparison.OrdinalIgnoreCase);
        var rules = root.TryGetProperty("findings", out var findings) && findings.ValueKind == JsonValueKind.Array
            ? findings.EnumerateArray()
                .Select(f => f.ValueKind == JsonValueKind.Object && f.TryGetProperty("ruleId", out var rule) && rule.ValueKind == JsonValueKind.String ? rule.GetString() : null)
                .OfType<string>().ToList()
            : [];
        return new GateSeen(passed, rules, File.GetLastWriteTimeUtc(path));
    }

    // "31 agent runs (19 implementer, 8 reviewer, 4 triage)" from runs.jsonl, when the file is there.
    private static IReadOnlyList<string> RunFacts(string? folder)
    {
        var path = folder is null ? null : Path.Combine(folder, "runs.jsonl");
        if (path is null || !File.Exists(path))
        {
            return [];
        }

        var roles = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path).Where(l => l.Length > 0))
        {
            try
            {
                using var json = JsonDocument.Parse(line);
                if (json.RootElement.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String)
                {
                    roles[role.GetString()!] = roles.GetValueOrDefault(role.GetString()!) + 1;
                }
            }
            catch (JsonException)
            {
                // A half-written last line is not counted.
            }
        }

        return roles.Count == 0 ? [] : [$"{roles.Values.Sum()} agent runs so far ({string.Join(", ", roles.OrderByDescending(r => r.Value).ThenBy(r => r.Key, StringComparer.Ordinal).Select(r => $"{r.Value} {r.Key}"))})"];
    }

    private sealed class Evidence(string? folder)
    {
        public IReadOnlyList<string> Of(IEnumerable<string> files) =>
            folder is null ? [] : [.. files.Append("runs.jsonl").Select(f => Path.Combine(folder, f)).Where(File.Exists)];
    }


    private static string OneLine(string text, int max)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..max].TrimEnd() + "...";
    }

    private static string Format(TimeSpan span) =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours} h {span.Minutes} min");
}
