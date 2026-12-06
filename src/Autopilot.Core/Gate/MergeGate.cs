using Autopilot.Core.Config;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate;

public static class MergeGate
{
    /// <summary>Paths no agent may change, whatever the config says.</summary>
    public static IReadOnlyList<string> ProtectedPaths { get; } = [".autopilot/**"];

    /// <summary>
    /// Built-in paths that always need a person to review (ADR 0051). Agents may still change them;
    /// the gate only adds a high-risk finding. This is the one place to change the list.
    /// </summary>
    public static IReadOnlyList<string> NeedsPersonPaths { get; } =
    [
        "CLAUDE.md",
        "AGENTS.md",
        ".claude/**",
        ".github/workflows/**",
        ".gitattributes",
        "src/Autopilot.Core/Prompts/*.md",
    ];

    private const int MaxNamesInMessage = 10;

    public static GateDecision Evaluate(GateInput input, AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(config);

        var gate = config.Gate;
        var changes = input.Changes ?? [];
        var findings = new List<GateFinding>();
        var warnings = new List<GateFinding>();

        bool IsTest(string path) => GlobMatcher.IsMatch(path, gate.TestPaths);

        // ---------- Scope ----------

        // Test files do not count toward the size limits: more tests never make a change riskier (D-034).
        // A task with a slice plan may change as much as its slices together, up to gate.maxSliceMultiplier times.
        var limits = SizeLimits(gate, input.Evidence?.Triage?.SliceCount ?? 1);
        var withSlices = limits.Multiplier > 1 ? $" ({limits.Multiplier} slices)" : string.Empty;
        var sourceFiles = changes.Count(c => !IsTest(c.Path));
        if (sourceFiles > limits.MaxFilesChanged)
        {
            findings.Add(new("scope.files",
                $"{sourceFiles} files changed outside tests; the limit is {limits.MaxFilesChanged}{withSlices}. Plan the work as vertical slices, or make it smaller."));
        }

        var sourceLines = changes.Where(c => !IsTest(c.Path)).Sum(c => c.AddedLines + c.RemovedLines);
        if (sourceLines > limits.MaxSourceLinesChanged)
        {
            findings.Add(new("scope.source-lines",
                $"{sourceLines} lines changed outside tests; the limit is {limits.MaxSourceLinesChanged}{withSlices}."));
        }

        var binary = changes.Where(c => c.Binary).Select(c => GlobMatcher.Normalize(c.Path)).ToList();
        if (binary.Count > 0)
        {
            findings.Add(new("scope.binary",
                $"Binary files changed; the gate cannot count or read them, so a person must check: {Names(binary)}.", HighRisk: true));
        }

        // ---------- Paths ----------

        var touched = changes
            .SelectMany(c => c.OldPath is null ? new[] { c.Path } : new[] { c.Path, c.OldPath })
            .Select(GlobMatcher.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var outside = touched.Where(p => !GlobMatcher.IsMatch(p, config.WritablePaths)).ToList();
        if (outside.Count > 0)
        {
            findings.Add(new("paths.allowed",
                $"Changed outside the writable paths: {Names(outside)}."));
        }

        var protectedPatterns = ProtectedPaths.Concat(ContextPaths.ProtectedPatterns(config.Context)).ToList();
        var protectedHits = touched.Where(p => GlobMatcher.IsMatch(p, protectedPatterns)).ToList();
        if (protectedHits.Count > 0)
        {
            findings.Add(new("paths.protected",
                $"Changed protected files that no agent may touch: {Names(protectedHits)}."));
        }

        var riskHits = touched.Where(p => GlobMatcher.IsMatch(p, config.RiskPaths)).ToList();
        if (riskHits.Count > 0)
        {
            findings.Add(new("paths.risk",
                $"Changed high-risk files; a person must review: {Names(riskHits)}.", HighRisk: true));
        }

        var needsPersonHits = touched.Where(p => GlobMatcher.IsMatch(p, NeedsPersonPaths)).ToList();
        if (needsPersonHits.Count > 0)
        {
            findings.Add(new("paths.needs-person",
                $"Changed files that always need a person to review: {Names(needsPersonHits)}.", HighRisk: true));
        }

        var symlinks = changes.Where(c => c.IsSymlink).Select(c => GlobMatcher.Normalize(c.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (symlinks.Count > 0)
        {
            findings.Add(new("paths.symlink",
                $"Symbolic links changed; a link can point outside the repository, so a person must review: {Names(symlinks)}.", HighRisk: true));
        }

        var submodules = changes.Where(c => c.IsSubmodule).Select(c => GlobMatcher.Normalize(c.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (submodules.Count > 0)
        {
            findings.Add(new("paths.submodule",
                $"Submodule pointers changed; a person must review: {Names(submodules)}.", HighRisk: true));
        }

        // ---------- Tests ----------

        var tests = input.Tests;
        if (tests is null)
        {
            findings.Add(new("tests.build", "No build and test facts were collected."));
        }
        else
        {
            if (!tests.BuildSucceeded)
            {
                findings.Add(new("tests.build", "The build failed on a clean checkout of the branch. See the gate log."));
            }

            if (!tests.TestsSucceeded)
            {
                findings.Add(new("tests.pass", "Tests failed on a clean checkout of the branch. See the gate log."));
            }

            if (!tests.TestCountsKnown)
            {
                warnings.Add(new("tests.count",
                    "test count unknown: no supported test report (TRX, JUnit XML, Jest/Vitest JSON) was found for the base or the branch run, so the count check was skipped. See the gate log and gate.testReport."));
            }
            else if (tests.TestCountAfter < tests.TestCountBefore)
            {
                findings.Add(new("tests.count",
                    $"Test count dropped from {tests.TestCountBefore} to {tests.TestCountAfter}."));
            }

            if (tests.SkipsAdded > 0)
            {
                findings.Add(new("tests.skips",
                    $"{tests.SkipsAdded} test(s) newly marked as skipped. Fix the tests instead of skipping them."));
            }
        }

        var deletedTests = changes
            .Where(c => (c.Kind == FileChangeKind.Deleted && IsTest(c.Path))
                        || (c.Kind == FileChangeKind.Renamed && c.OldPath is not null && IsTest(c.OldPath) && !IsTest(c.Path)))
            .Select(c => GlobMatcher.Normalize(c.Kind == FileChangeKind.Deleted ? c.Path : c.OldPath!))
            .ToList();
        if (deletedTests.Count > 0)
        {
            findings.Add(new("tests.deleted", $"Test files were deleted: {Names(deletedTests)}."));
        }

        // ---------- Evidence ----------

        var evidence = input.Evidence;
        if (evidence is null || string.IsNullOrWhiteSpace(evidence.WorkItemId))
        {
            findings.Add(new("evidence.work-item", "The change is not linked to a work item."));
        }

        if (evidence?.Triage is null)
        {
            findings.Add(new("evidence.triage", "No triage result; the work item was never marked agent-ready."));
        }
        else if (evidence.Triage.Label != Core.TriageLabel.AgentReady)
        {
            findings.Add(new("evidence.triage",
                $"Triage marked the work item {evidence.Triage.Label}, not AgentReady."));
        }

        if (evidence?.SelfReview is null)
        {
            findings.Add(new("evidence.self-review", "The implementer gave no self-review."));
        }

        if (evidence?.Review is null)
        {
            findings.Add(new("evidence.review", "No reviewer verdict."));
        }
        else if (evidence.Review.Verdict != Core.ReviewVerdict.Approve)
        {
            findings.Add(new("evidence.review",
                $"The reviewer said {evidence.Review.Verdict}, not Approve."));
        }

        if (gate.RequireTestChange)
        {
            var sourceChanged = changes.Any(c => !IsTest(c.Path));
            // A test must gain at least one line; removing or renaming tests proves nothing.
            var testChanged = changes.Any(c => c.Kind != FileChangeKind.Deleted && IsTest(c.Path) && c.AddedLines > 0);
            if (sourceChanged && !testChanged)
            {
                findings.Add(new("evidence.test-change",
                    "Code outside tests changed but no line was added to a test file."));
            }
        }

        return new GateDecision(findings.Count == 0 ? GateOutcome.Passed : GateOutcome.Rejected, findings) { Warnings = warnings };
    }

    /// <summary>The size limits of a whole task with this many slices, and the multiplier used.</summary>
    public sealed record TaskSizeLimits(int MaxFilesChanged, int MaxSourceLinesChanged, int Multiplier);

    /// <summary>
    /// The per-task size limits times the slice count, the multiplier capped at <c>gate.maxSliceMultiplier</c>
    /// (at least 1). A task without a plan has one slice and keeps the plain limits.
    /// </summary>
    public static TaskSizeLimits SizeLimits(GateConfig gate, int slices)
    {
        ArgumentNullException.ThrowIfNull(gate);
        var multiplier = Math.Max(1, Math.Min(slices, Math.Max(1, gate.MaxSliceMultiplier)));
        return new TaskSizeLimits(
            (int)Math.Min(int.MaxValue, (long)gate.MaxFilesChanged * multiplier),
            (int)Math.Min(int.MaxValue, (long)gate.MaxSourceLinesChanged * multiplier),
            multiplier);
    }

    private static string Names(IReadOnlyList<string> paths)
    {
        var shown = string.Join(", ", paths.Take(MaxNamesInMessage));
        return paths.Count > MaxNamesInMessage ? $"{shown} and {paths.Count - MaxNamesInMessage} more" : shown;
    }
}
