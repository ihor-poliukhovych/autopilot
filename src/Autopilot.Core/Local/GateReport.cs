using System.Globalization;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Local;

/// <summary>One changed file as the gate saw it.</summary>
public sealed record GateReportFile(string Path, FileChangeKind Kind, int Added, int Removed, bool Binary, bool Test, string? OldPath = null);

/// <summary>What the gate knew about the agent's evidence, without the full texts.</summary>
public sealed record GateReportEvidence(
    string WorkItemId,
    string? Triage,
    bool SelfReviewPresent,
    string? ReviewVerdict,
    int ReviewFindings,
    int TestLinesAdded);

/// <summary>The approval tier of the diff and the people it asks for. Advice only: it never changes the gate outcome.</summary>
public sealed record GateReportApproval(string Tier, int RequiredPeople, IReadOnlyList<string> RequiredGroups, bool BotMayApprove, int PeopleWithFindings, bool OpenFindings, string Line)
{
    public static GateReportApproval From(ApprovalTierResult tier, bool openFindings)
    {
        var people = tier.PeopleFor(openFindings);
        var groups = tier.RequiredGroups.Count == 0 ? string.Empty : $", one from {string.Join(" / ", tier.RequiredGroups)}";
        var bot = tier.BotMayApprove ? "; the automated review may approve" : string.Empty;
        var extra = openFindings && tier.EscalateOnFindings > 0 ? " (open review findings)" : string.Empty;
        var line = $"{tier.Tier}: {people} {(people == 1 ? "person" : "people")} needed{extra}{groups}{bot}. A person still merges.";
        return new GateReportApproval(tier.Tier, tier.RequiredPeople, tier.RequiredGroups, tier.BotMayApprove, people, openFindings, line);
    }

    /// <summary>The one-line approval advice stored in the <c>gate.json</c> of a run folder, or null when there is none or it cannot be read.</summary>
    public static string? ReadLine(string runFolder)
    {
        try
        {
            var file = System.IO.Path.Combine(runFolder, GateReport.FileName);
            if (!File.Exists(file))
            {
                return null;
            }

            using var json = JsonDocument.Parse(File.ReadAllText(file));
            return json.RootElement.TryGetProperty("approval", out var approval)
                && approval.ValueKind == JsonValueKind.Object
                && approval.TryGetProperty("line", out var line)
                && line.ValueKind == JsonValueKind.String
                    ? line.GetString()
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// The gate's decision together with the facts it decided on. Written as <c>gate.json</c> next to
/// <c>PULL_REQUEST.md</c> or <c>REJECTED.md</c>, so a person can check the decision without re-running it.
/// </summary>
public sealed record GateReport(
    GateOutcome Outcome,
    bool HighRisk,
    IReadOnlyList<GateFinding> Findings,
    IReadOnlyList<GateReportFile> Files,
    int FilesChanged,
    int SourceLinesChanged,
    int TestLinesChanged,
    bool BuildSucceeded,
    bool TestsSucceeded,
    int TestCountBefore,
    int TestCountAfter,
    int SkipsAdded,
    bool TestCountsKnown,
    GateReportEvidence Evidence,
    IReadOnlyList<GateFinding>? Warnings = null,
    GateReportApproval? Approval = null,
    IReadOnlyList<GateLimitLine>? Limits = null)
{
    public const string FileName = "gate.json";

    /// <summary>Lines changed in generated files (gate.generatedPaths); they are not in <see cref="SourceLinesChanged"/> (ADR 0228). Left out when 0.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int GeneratedLinesChanged { get; init; }

    /// <summary>Set when the gate did not build or test because the evidence already rejected the change (ADR 0052): why. The test facts are then empty.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? NotBuiltOrTested { get; init; }

    /// <summary>True when the branch's test run was cut off, so its result and count were not judged (ADR 0052). Left out otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TestsCutOff { get; init; }

    /// <summary>How each new or changed test class does on the base commit. Information only; left out when null or empty.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BaseTestResult>? NewTestsOnBase { get; init; }

    /// <summary>The size class of the change, computed in code from <see cref="SourceLinesChanged"/>. Written to gate.json as "sizeClass".</summary>
    [System.Text.Json.Serialization.JsonPropertyName("sizeClass")]
    public string SizeClassName => SizeClass(SourceLinesChanged);

    /// <summary>The one place for the size thresholds: XS up to 10 lines, S 50, M 200, L 500, XL above.</summary>
    public static string SizeClass(int sourceLinesChanged) => sourceLinesChanged switch
    {
        <= 10 => "XS",
        <= 50 => "S",
        <= 200 => "M",
        <= 500 => "L",
        _ => "XL",
    };

    /// <summary>Tests of the branch run that passed when run again alone. Empty when none.</summary>
    public IReadOnlyList<string> FlakyTests { get; init; } = [];

    /// <summary>Tests that ran on the branch and not on the base. Left out of gate.json when unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AddedTests { get; init; }

    /// <summary>Tests that ran on the base and not on the branch. Left out of gate.json when unknown.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RemovedTests { get; init; }

    /// <summary>
    /// Changed projects that no test project covers (ADR 0108): the gate did not test them, and it does not say it did.
    /// Left out of gate.json when empty.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? NoTestCovers { get; init; }

    /// <summary>With gate.scope "ci" (ADR 0236): the test filter each test project ran with, "project: filter". Left out of gate.json otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? TestFilters { get; init; }

    /// <summary>With gate.scope "ci": where the base result came from (a fresh run, the cache for that base tree, or another task's run).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BaseResultSource { get; init; }

    /// <summary>The base commit's failing tests (ADR 0162); left out of gate.json when the base is green.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BaseRedFact? BaseRed { get; init; }

    /// <summary>How many test names a row of the facts table lists before it only counts the rest.</summary>
    public const int MaxListedTests = 20;

    public static GateReport Create(GateInput input, GateDecision decision, AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(config);

        var testPaths = config.Gate?.TestPaths ?? [];
        var files = (input.Changes ?? [])
            .Select(c => new GateReportFile(
                GlobMatcher.Normalize(c.Path),
                c.Kind,
                c.AddedLines,
                c.RemovedLines,
                c.Binary,
                GlobMatcher.IsMatch(c.Path, testPaths),
                c.OldPath is null ? null : GlobMatcher.Normalize(c.OldPath)))
            .ToList();
        var generatedPaths = config.Gate?.GeneratedPaths ?? [];
        var generatedLines = files.Where(f => !f.Test && GlobMatcher.IsMatch(f.Path, generatedPaths)).Sum(f => f.Added + f.Removed);
        var tests = input.Tests;
        var evidence = input.Evidence;
        return new GateReport(
            decision.Outcome,
            decision.HighRisk,
            decision.Findings,
            files,
            files.Count,
            files.Where(f => !f.Test).Sum(f => f.Added + f.Removed) - generatedLines,
            files.Where(f => f.Test).Sum(f => f.Added + f.Removed),
            tests?.BuildSucceeded ?? false,
            tests?.TestsSucceeded ?? false,
            tests?.TestCountBefore ?? 0,
            tests?.TestCountAfter ?? 0,
            tests?.SkipsAdded ?? 0,
            tests?.TestCountsKnown ?? false,
            new GateReportEvidence(
                evidence?.WorkItemId ?? string.Empty,
                evidence?.Triage is null ? null : TriageStore.Label(evidence.Triage.Label),
                evidence?.SelfReview is not null,
                evidence?.Review is null ? null : evidence.Review.Verdict == ReviewVerdict.Approve ? "approve" : "request-changes",
                evidence?.Review?.Findings.Count ?? 0,
                files.Where(f => f.Test && f.Kind != FileChangeKind.Deleted).Sum(f => f.Added)),
            decision.Warnings,
            GateReportApproval.From(
                ApprovalTierClassifier.Classify(files.Select(f => f.Path).Concat(files.Where(f => f.OldPath is not null).Select(f => f.OldPath!)), config),
                (evidence?.Review?.Findings.Count ?? 0) > 0),
            decision.Limits)
        {
            GeneratedLinesChanged = generatedLines,
            NotBuiltOrTested = tests?.NotRun,
            TestsCutOff = tests?.TestsCutOff ?? false,
            NewTestsOnBase = tests?.NewTestsOnBase is { Count: > 0 } onBase ? onBase : null,
            FlakyTests = tests?.FlakyTests ?? [],
            AddedTests = tests?.AddedTests,
            RemovedTests = tests?.RemovedTests,
            BaseRed = tests?.BaseRed,
            NoTestCovers = tests?.UncoveredProjects is { Count: > 0 } uncovered ? uncovered : null,
            TestFilters = tests?.TestFilters is { Count: > 0 } filters ? filters : null,
            BaseResultSource = tests?.BaseResultSource,
        };
    }

    public string ToJson() => JsonSerializer.Serialize(this, ConfigLoader.JsonOptions);

    /// <summary>
    /// True when the <c>gate.json</c> of a run folder shows a Passed gate and an Approve reviewer verdict.
    /// False when the file is missing or unreadable, or shows anything else.
    /// </summary>
    public static bool ReadPassedAndApproved(string runFolder)
    {
        try
        {
            var file = System.IO.Path.Combine(runFolder, FileName);
            if (!File.Exists(file))
            {
                return false;
            }

            using var json = JsonDocument.Parse(File.ReadAllText(file));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGet(root, "outcome", out var outcome)
                || !TryGet(root, "evidence", out var evidence)
                || evidence.ValueKind != JsonValueKind.Object
                || !TryGet(evidence, "reviewVerdict", out var verdict))
            {
                return false;
            }

            var passed = outcome.ValueKind == JsonValueKind.String
                ? string.Equals(outcome.GetString(), nameof(GateOutcome.Passed), StringComparison.OrdinalIgnoreCase)
                : outcome.ValueKind == JsonValueKind.Number && outcome.TryGetInt32(out var n) && n == (int)GateOutcome.Passed;
            return passed && verdict.ValueKind == JsonValueKind.String
                && string.Equals(verdict.GetString(), "approve", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return false;
        }

        static bool TryGet(JsonElement element, string name, out JsonElement value)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }

            value = default;
            return false;
        }
    }

    public async Task WriteAsync(string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(System.IO.Path.Combine(folder, FileName), ToJson(), ct).ConfigureAwait(false);
    }

    /// <summary>The facts as a short markdown table, for PULL_REQUEST.md and REJECTED.md.</summary>
    public string FactsTable()
    {
        var text = new StringBuilder();
        text.AppendLine("| Fact | Value |");
        text.AppendLine("|---|---|");
        text.AppendLine($"| Files changed | {FilesChanged}{BinaryNote()} |");
        text.AppendLine($"| Lines changed outside tests | {N(SourceLinesChanged)} |");
        foreach (var limit in Limits ?? [])
        {
            text.AppendLine($"| Limit | {limit.Text} |");
        }

        text.AppendLine($"| Size class | {SizeClassName} |");
        text.AppendLine($"| Lines changed in tests | {N(TestLinesChanged)} |");
        if (GeneratedLinesChanged > 0)
        {
            text.AppendLine($"| Lines changed in generated files | {N(GeneratedLinesChanged)} |");
        }

        text.AppendLine($"| Build on a clean checkout | {(NotBuiltOrTested is not null ? NotBuiltOrTested : BuildSucceeded ? "succeeded" : "failed")} |");
        text.AppendLine($"| Tests on a clean checkout | {(NotBuiltOrTested is not null ? "not run" : TestsCutOff ? "cut off (the run did not finish)" : TestsSucceeded ? "passed" : "failed")} |");
        text.AppendLine(NotBuiltOrTested is not null || TestsCutOff
            ? "| Test count (base -> branch) | not compared |"
            : TestCountsKnown
            ? $"| Test count (base -> branch) | {N(TestCountBefore)} -> {N(TestCountAfter)} |"
            : "| Test count (base -> branch) | test count unknown (could not be counted) |");
        if (BaseRed is { } red)
        {
            text.AppendLine($"| Base commit | {red.Message} |");
        }

        text.AppendLine($"| Tests added | {TestList(AddedTests)} |");
        text.AppendLine($"| Tests removed | {TestList(RemovedTests)} |");
        text.AppendLine($"| Tests newly skipped | {SkipsAdded} |");
        var flaky = FlakyTests ?? [];
        text.AppendLine(flaky.Count > 0
            ? $"| Flaky tests (passed when run again alone) | {flaky.Count}: {string.Join(", ", flaky.Select(n => $"`{n}`"))} |"
            : "| Flaky tests (passed when run again alone) | none |");
        text.AppendLine($"| Triage | {Evidence.Triage ?? "none"} |");
        text.AppendLine($"| Self-review | {(Evidence.SelfReviewPresent ? "present" : "missing")} |");
        text.AppendLine($"| Reviewer | {Evidence.ReviewVerdict ?? "no review"} |");
        if (Approval is not null)
        {
            text.AppendLine($"| Approval tier (advice only) | {Approval.Line} |");
        }

        text.AppendLine();
        if (Files.Count > 0)
        {
            text.AppendLine("| File | Change | Added | Removed |");
            text.AppendLine("|---|---|---|---|");
            foreach (var file in Files)
            {
                var kind = file.Kind.ToString().ToLowerInvariant() + (file.Test ? ", test" : string.Empty);
                var path = file.OldPath is null ? file.Path : $"{file.OldPath} -> {file.Path}";
                var added = file.Binary ? "binary" : N(file.Added);
                var removed = file.Binary ? "binary" : N(file.Removed);
                text.AppendLine($"| `{path}` | {kind} | {added} | {removed} |");
            }

            text.AppendLine();
        }

        if (NewTestsOnBase is { Count: > 0 })
        {
            text.AppendLine("### New tests on the base commit");
            text.AppendLine();
            text.AppendLine("| Test class | File | On the base |");
            text.AppendLine("|---|---|---|");
            foreach (var result in NewTestsOnBase)
            {
                text.AppendLine($"| `{result.ClassName}` | `{result.File}` | {BaseLabel(result.Outcome)} |");
            }

            text.AppendLine();
        }

        return text.ToString();
    }

    private static string TestList(IReadOnlyList<string>? names)
    {
        if (names is null)
        {
            return "unknown";
        }

        if (names.Count == 0)
        {
            return "0";
        }

        // A name from a report may hold a pipe or a line break, which would break the table row.
        var listed = names.Take(MaxListedTests)
            .Select(n => $"`{n.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal)}`");
        var more = names.Count > MaxListedTests ? $" ({N(names.Count - MaxListedTests)} more not shown)" : string.Empty;
        return $"{N(names.Count)}: {string.Join(", ", listed)}{more}";
    }

    private static string BaseLabel(BaseTestOutcome outcome) => outcome switch
    {
        BaseTestOutcome.FailsOnBase => "fails on base (proves the fix)",
        BaseTestOutcome.PassesOnBase => "passes on base (proves nothing)",
        BaseTestOutcome.NotRunOnBase => "not run on base (the test filter leaves it out)",
        BaseTestOutcome.EnvironmentOnBase => "not proved (failed on base only because of the computer)",
        _ => "does not build on base",
    };

    private string BinaryNote()
    {
        var binary = Files.Count(f => f.Binary);
        return binary == 0 ? string.Empty : $" ({binary} binary)";
    }

    private static string N(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
}
