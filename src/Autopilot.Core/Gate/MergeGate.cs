using Autopilot.Core.Facts;
using Autopilot.Core.Config;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate;

public static class MergeGate
{
    /// <summary>
    /// Paths no agent may change, whatever the config says: the project's settings, and the repository's <c>.mcp.json</c>, whose
    /// commands Autopilot starts for the servers a project or a schedule lists (ADR 0337).
    /// </summary>
    public static IReadOnlyList<string> ProtectedPaths { get; } = [".autopilot/**", ".mcp.json"];

    /// <summary>
    /// Built-in paths that always need a person to review (ADR 0252, ADR 0335, ADR 0341). Agents may still change them;
    /// the gate only adds a high-risk finding. This is the one place to change the list.
    /// </summary>
    public static IReadOnlyList<string> NeedsPersonPaths { get; } =
    [
        // An agent and git read these in every folder (ADR 0341).
        "**/CLAUDE.md",
        "**/CLAUDE.local.md",
        "**/AGENTS.md",
        "**/.claude/**",
        ".github/workflows/**",
        "**/.gitattributes",
        "src/Autopilot.Core/Prompts/*.md",
        "src/Autopilot.Core/Prompts/*.schema.json",
        "src/Autopilot.Core/Prompts/PromptLibrary.cs",
        // The code that enforces the safety rules (ADR 0335).
        "src/Autopilot.Core/Policy/**",
        "src/Autopilot.Core/Gate/**",
        "src/Autopilot.Core/Facts/**",
        "src/Autopilot.Core/Paths/GlobMatcher.cs",
        "src/Autopilot.Core/Process/**",
        "src/Autopilot.Core/PullRequests/AutoMerge.cs",
        "src/Autopilot.Core/PullRequests/GitHubPublisher.cs",
        "src/Autopilot.Core/Pipeline/NeedsPersonHold.cs",
        "src/Autopilot.Core/Pool/PoolMaster*.cs",
        "src/Autopilot.Core/Pool/MasterAnswering.cs",
        "src/Autopilot.Core/Pool/DeferRules.cs",
        "src/Autopilot.ClaudeCode/**",
        "src/Autopilot.Core/Pool/PoolAutoMergeGuard.cs",
        "src/Autopilot.Core/Pool/PublishedMergeGate.cs",
        "src/Autopilot.Core/Pool/SecurityTask.cs",
        "src/Autopilot.Cli/Program.cs",
        "src/Autopilot.Cli/CliApp.cs",
        "src/Autopilot.Cli/Commands/HookCommand.cs",
    ];

    private const int MaxNamesInMessage = 10;

    /// <summary>The warning that names red tests the task's paths do not cover (ADR 0317).</summary>
    public const string RedTestPathsRule = "scope.red-test";

    /// <summary>
    /// The warning that holds a change for a person because its added tests are in a language the .NET test command does not
    /// run (ADR 0336), because the filter of that command leaves out the only test class that could still prove it, or because that
    /// class failed on the base only from the environment (ADR 0346). The change is published as a draft, uses no retry and is never auto-merged.
    /// </summary>
    public const string TestsNotRunRule = "evidence.tests-not-run";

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
        // The task's gate:files=N and gate:source=N labels are read by GateLimitResolver; the task text never is.
        var limits = GateLimitResolver.Resolve(null, gate, input.Evidence?.Labels, input.Evidence?.Triage?.SliceCount ?? 1);
        warnings.AddRange(limits.Warnings.Select(w => new GateFinding(OverrideRule, w)));
        string Slices(string source) =>
            limits.Multiplier > 1 && source != GateLimitResolver.TaskSource ? $" ({limits.Multiplier} slices)" : string.Empty;
        // Neither does what the pipeline wrote itself (the task's own design mockup) or documentation (gate.docPaths) (ADR 0136) or generated files (gate.generatedPaths, ADR 0228).
        var counted = changes
            .Where(c => !IsTest(c.Path) && !TaskScope.IsOwnMockup(c.Path, input.Evidence?.WorkItemId) && !GlobMatcher.IsMatch(c.Path, gate.DocPaths ?? []) && !GlobMatcher.IsMatch(c.Path, gate.GeneratedPaths ?? []))
            .ToList();
        var sourceFiles = counted.Count;
        if (sourceFiles > limits.MaxFilesChanged)
        {
            findings.Add(new("scope.files",
                $"{sourceFiles} files changed outside tests and documentation; the limit is {limits.MaxFilesChanged}{Slices(limits.FilesSource)}. Counted: {CountedLines(counted)}. Plan the work as vertical slices, or make it smaller."));
        }

        var sourceLines = counted.Sum(c => c.AddedLines + c.RemovedLines);
        if (sourceLines > limits.MaxSourceLinesChanged)
        {
            findings.Add(new("scope.source-lines",
                $"{sourceLines} lines changed outside tests and documentation; the limit is {limits.MaxSourceLinesChanged}{Slices(limits.SourceLinesSource)}. Counted: {CountedLines(counted)}."));
        }

        var testLines = changes.Where(c => IsTest(c.Path)).Sum(c => c.AddedLines);
        if (gate.MaxTestLinesAdded > 0 && testLines > gate.MaxTestLinesAdded)
        {
            warnings.Add(new("tests.budget",
                $"{testLines} lines added to test files; the budget is {gate.MaxTestLinesAdded}. Extend existing tests instead of adding new ones."));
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

        if (input.Evidence?.Triage?.TaskPaths is { Count: > 0 } taskPaths)
        {
            // A red test nobody changed since the red-test step wrote it is the pool's own, not the implementer's (ADR 0317).
            // It is matched on the path as git spells it, before the list is normalised: a file that differs only in case
            // or in a backslash is another file and stays reported.
            var redTests = new HashSet<string>(input.Evidence.UnchangedRedTests ?? [], StringComparer.Ordinal);
            var redOutside = new List<string>();
            var rest = new List<string>();
            foreach (var change in changes)
            {
                // It must also be new against the judged base. When the base has got a file at that path meanwhile, the same
                // red test replaces another task's work, and the change is no longer only the pool's own.
                var ownRed = change.Kind is FileChangeKind.Added or FileChangeKind.Renamed
                    && redTests.Contains(change.Path) && IsTest(change.Path) && !GlobMatcher.IsMatch(change.Path, taskPaths);
                (ownRed ? redOutside : rest).Add(GlobMatcher.Normalize(change.Path));
                if (change.OldPath is not null)
                {
                    rest.Add(GlobMatcher.Normalize(change.OldPath));
                }
            }

            if (redOutside.Count > 0)
            {
                warnings.Add(new(RedTestPathsRule,
                    $"Allowed outside this task's paths, because the red-test step created them, nobody changed them since and neither the judged base nor the current base branch has anything there: {Names(redOutside)}."));
            }

            // The mockup the Spec step committed for this task is the harness's own file, never the implementer's (task 856).
            var outsideTask = rest
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => !GlobMatcher.IsMatch(p, taskPaths) && !TaskScope.IsOwnMockup(p, input.Evidence.WorkItemId))
                .ToList();
            if (outsideTask.Count > 0)
            {
                findings.Add(new("scope.task-paths",
                    $"Changed outside the paths this task allows ({string.Join(", ", taskPaths)}): {Names(outsideTask)}. Revert those changes."));
            }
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
        else if (tests.NotRun is not null)
        {
            // The gate did not build or test because the evidence below already rejects the change (ADR 0052). No
            // tests.* rule reads the empty facts; the check at the end fails closed when nothing else rejects.
        }
        else if (tests.TestsCutOff)
        {
            // A run that was cut off says nothing about the tests or their number: no drop is reported (ADR 0052).
            findings.Add(new(TestsCutOffRule, TestsCutOffMessage));
        }
        else
        {
            if (!tests.BuildSucceeded)
            {
                findings.Add(new("tests.build", "The build failed on a clean checkout of the branch. See the gate log."));
            }

            if (!tests.TestsSucceeded)
            {
                // Tests that fail on the base too are not the change's failures (ADR 0130).
                if (SplitFailures(tests) is { OnBase.Count: > 0 } split)
                {
                    warnings.Add(new(BaseFailingRule,
                        $"{split.OnBase.Count} test(s) fail on the branch and on the base, so they do not reject the change: {string.Join(", ", split.OnBase)}."));
                    if (split.New.Count > 0)
                    {
                        findings.Add(new("tests.pass",
                            $"Tests failed on a clean checkout of the branch that do not fail on the base: {FailedList(split.New, tests)}. See the gate log."));
                    }
                }
                else if (tests.CommandTooLong && FailedList(null, tests) is null)
                {
                    findings.Add(new("tests.pass", "The test command did not start on a clean checkout of the branch: the command line is too long for the shell. See the gate log."));
                }
                else
                {
                    findings.Add(new("tests.pass", FailedList(null, tests) is { } named
                        ? $"Tests failed on a clean checkout of the branch: {named}. See the gate log."
                        : "Tests failed on a clean checkout of the branch. See the gate log."));
                }
            }

            if (tests.BaseRed is { } baseRed)
            {
                // The base itself fails tests (ADR 0162): not the change's failure, but a gate that hides it would treat the base as correct.
                warnings.Add(new(BaseRedRule, $"{char.ToUpperInvariant(baseRed.Message[0])}{baseRed.Message[1..]}, so a regression in those tests cannot show. Commit {baseRed.Commit[..Math.Min(12, baseRed.Commit.Length)]}."));
            }

            if (tests.FlakyTests.Count > 0)
            {
                // A test passed only when run again alone (ADR 0161): the gate passes, but a person should see which tests (ADR 0189).
                warnings.Add(new(FlakyRule,
                    $"flaky: {tests.FlakyTests.Count} test(s) failed and passed only when run again alone: {string.Join(", ", tests.FlakyTests.Take(MaxNamesInMessage))}"
                    + (tests.FlakyTests.Count > MaxNamesInMessage ? $" and {tests.FlakyTests.Count - MaxNamesInMessage} more" : string.Empty)
                    + ". A race the change introduced could hide behind a rerun; look at them before you merge."));
            }

            if (tests.CountsNotComparable is { } notComparable)
            {
                warnings.Add(new("tests.count",
                    $"Test count not compared ({tests.TestCountBefore} on the base, {tests.TestCountAfter} on the branch): {notComparable}. See ADR 0176 and ADR 0185."));
            }
            else if (!tests.TestCountsKnown)
            {
                warnings.Add(new("tests.count",
                    "test count unknown: no supported test report (TRX, JUnit XML, Jest/Vitest JSON) was found for the base or the branch run, so the count check was skipped. See the gate log and gate.testReport."));
            }
            else if (tests.TestCountAfter < tests.TestCountBefore)
            {
                if (HasConsolidationLabel(input.Evidence) && tests.TestNamesBefore is { } namesBefore && tests.TestNamesAfter is { } namesAfter)
                {
                    // A person labelled the task as a consolidation (ADR 0088): the drop is allowed, and every test that
                    // ran on the base and not on the branch is named, none cut off.
                    var after = new HashSet<string>(namesAfter, StringComparer.Ordinal);
                    var removed = namesBefore.Where(n => !after.Contains(n)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                    var list = removed.Count > 0
                        ? $" {removed.Count} test(s) ran on the base and not on the branch: {string.Join(", ", removed)}."
                        : " No test name is missing on the branch (the removed tests are cases of a theory or a repeated name).";
                    warnings.Add(new("tests.count",
                        $"Test count dropped from {tests.TestCountBefore} to {tests.TestCountAfter}; allowed because the task has the label '{ConsolidationLabel}'.{list}"));
                }
                else
                {
                    findings.Add(new("tests.count",
                        $"Test count dropped from {tests.TestCountBefore} to {tests.TestCountAfter}{CountedIn(tests)}."));
                }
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

        if (ReviewFinding(evidence) is { } reviewFinding)
        {
            findings.Add(reviewFinding);
        }

        foreach (var failure in evidence?.RegenerateFailures ?? [])
        {
            findings.Add(new(Pipeline.GeneratedFiles.Rule, failure));
        }

        if (gate.RequireTestChange)
        {
            // CSS and documentation (gate.docPaths) have nothing a test could check. A rename counts by both names: code renamed to a doc is code.
            var docPaths = gate.DocPaths ?? [];
            var sourceChanged = changes.Any(c => !IsTest(c.Path)
                && !(IsCssOrDoc(c.Path, docPaths) && (c.OldPath is null || IsTest(c.OldPath) || IsCssOrDoc(c.OldPath, docPaths))));
            // A test must gain at least one line; removing or renaming tests proves nothing.
            var testChanged = changes.Any(c => c.Kind != FileChangeKind.Deleted && IsTest(c.Path) && c.AddedLines > 0);
            var onBase = tests?.NewTestsOnBase;
            if (sourceChanged && HasRefactorLabel(input.Evidence))
            {
                // Only a person's label exempts a task; triage never does (ADR 0191).
                warnings.Add(new(TestChangeRule,
                    $"No failing test is required: the task has the label '{RefactorLabel}', set by a person, so it is a refactor without a behaviour change."));
            }
            else if (sourceChanged && !testChanged)
            {
                findings.Add(new(TestChangeRule,
                    "Code outside tests changed but no line was added to a test file."));
            }
            else if (sourceChanged && onBase is { Count: 0 })
            {
                // .NET: the changed test files declare no test class (a helper, a data file, a comment), so nothing proves the change.
                findings.Add(new(TestChangeRule,
                    "Code outside tests changed but no added or changed test fails on the base: the changed test files declare no test class."));
            }
            else if (sourceChanged && onBase is { Count: > 0 })
            {
                // .NET: an added or changed test class must fail on the base, or not build there, and pass on the branch.
                var proven = onBase.Any(r => r.Outcome is BaseTestOutcome.FailsOnBase or BaseTestOutcome.DoesNotBuildOnBase);
                // A class that the project's own test filter leaves out has no result there: it is no proof, and no reason to reject either.
                var notRun = onBase.Where(r => r.Outcome == BaseTestOutcome.NotRunOnBase).Select(r => r.ClassName).Distinct(StringComparer.Ordinal).ToList();
                var passed = onBase.Where(r => r.Outcome == BaseTestOutcome.PassesOnBase).Select(r => r.ClassName).Distinct(StringComparer.Ordinal).ToList();
                var environment = onBase.Where(r => r.Outcome == BaseTestOutcome.EnvironmentOnBase).Select(r => r.ClassName).Distinct(StringComparer.Ordinal).ToList();
                if (environment.Count > 0 && !proven)
                {
                    // ADR 0346: nothing is proved, and nothing is known against the change either.
                    warnings.Add(new(TestsNotRunRule,
                        $"These added or changed test classes failed on the base only because of the computer (the inotify limit, the limit of open files or a crashed test host), also when they were repeated: {Names(environment)}. That does not prove the change, and no other class proves it. A person must review it; it is not auto-merged."));
                }
                else if (notRun.Count > 0 && passed.Count > 0 && !proven)
                {
                    // Without the class that was left out this change is rejected. One more class that never runs must not turn that into a mere warning.
                    warnings.Add(new(TestsNotRunRule,
                        $"No added or changed test fails on the base: these test classes pass there too: {Names(passed)}. These were run neither on the base nor on the branch, because the filter of commands.test leaves them out: {Names(notRun)}. So nothing proves the change. A person must review it; it is not auto-merged."));
                }
                else if (notRun.Count > 0)
                {
                    warnings.Add(new(TestChangeRule,
                        $"These added or changed test classes were not run on the base, because the filter of commands.test leaves them out: {string.Join(", ", notRun.Take(MaxNamesInMessage))}. They prove nothing about the change."
                        + (proven ? string.Empty : " No other class fails there, so the rule only checked that a line was added to a test file.")));
                }
                else if (!proven)
                {
                    var names = string.Join(", ", onBase.Select(r => r.ClassName).Distinct(StringComparer.Ordinal).Take(MaxNamesInMessage));
                    findings.Add(new(TestChangeRule,
                        $"Code outside tests changed but no added or changed test fails on the base; these test classes pass there too: {names}. A test that also passes without the change proves nothing."));
                }
            }
            else if (sourceChanged && tests?.NotRun is null
                && OtherLanguageTests.HeldForPerson(changes, gate.TestPaths, config.Commands.Test) is { Count: > 0 } notRun)
            {
                warnings.Add(new(TestsNotRunRule,
                    $"The added tests were not run, neither on the base nor on the branch, because the test command is .NET: {Names(notRun)}. A person must review this change; it is not auto-merged."));
            }
            else if (sourceChanged && tests is not null && tests.NotRun is null)
            {
                warnings.Add(new(TestChangeRule,
                    "The added tests were not run on the base (not a .NET test class, or the base run was not possible), so the rule only checked that a line was added to a test file."));
            }
        }

        if (tests?.NotRun is not null && findings.Count == 0)
        {
            // Never a pass without a build and a test run.
            findings.Add(new("tests.build", "No build and test facts were collected."));
        }

        GateLimitLine[] limitLines =
        [
            new("files", sourceFiles, limits.MaxFilesChanged, limits.FilesSource),
            new("source lines", sourceLines, limits.MaxSourceLinesChanged, limits.SourceLinesSource),
        ];
        return new GateDecision(findings.Count == 0 ? GateOutcome.Passed : GateOutcome.Rejected, findings) { Warnings = warnings, Limits = limitLines };
    }

    /// <summary>The rule id of the warning about an ignored gate limit label.</summary>
    public const string OverrideRule = "gate.override";

    /// <summary>The label a person sets on a task that merges duplicate tests; it lets the test count drop (ADR 0088).</summary>
    public const string ConsolidationLabel = "consolidation";

    /// <summary>True when the task carries the <c>consolidation</c> label (case ignored).</summary>
    public static bool HasConsolidationLabel(Evidence? evidence) =>
        evidence?.Labels?.Any(l => string.Equals(l?.Trim(), ConsolidationLabel, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The rule id of the test-change evidence.</summary>
    public const string TestChangeRule = "evidence.test-change";

    /// <summary>The label a person sets on a refactor without a behaviour change; such a task needs no failing test (ADR 0191).</summary>
    public const string RefactorLabel = "refactor";

    /// <summary>True when the task carries the <c>refactor</c> label (case ignored). Only task labels are read, never triage.</summary>
    public static bool HasRefactorLabel(Evidence? evidence) =>
        evidence?.Labels?.Any(l => string.Equals(l?.Trim(), RefactorLabel, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The rule id of the reviewer's verdict.</summary>
    public const string ReviewRule = "evidence.review";

    /// <summary>The <c>evidence.review</c> finding of a verdict that is missing or not Approve; null for an approval.</summary>
    public static GateFinding? ReviewFinding(ReviewResult? review) =>
        review is null ? new(ReviewRule, "No reviewer verdict.")
        : review.Verdict != Core.ReviewVerdict.Approve ? new(ReviewRule, $"The reviewer said {review.Verdict}, not Approve.")
        : null;

    /// <summary>
    /// The <c>evidence.review</c> finding of the evidence. The current verdict must be an approval. When it is a delta
    /// review (ADR 0056: it read only the part since a gated head), every earlier round it stands on must be an approval
    /// too, and there must be one; a delta attempt whose reviewer read the whole change needs only the current verdict.
    /// </summary>
    public static GateFinding? ReviewFinding(Evidence? evidence)
    {
        if (ReviewFinding(evidence?.Review) is { } current)
        {
            return current;
        }

        if (evidence?.Delta is not { FullReview: false } delta)
        {
            return null;
        }

        if (delta.Earlier.Count == 0)
        {
            return new(ReviewRule, "The review read only the part since an earlier head, and no approved review of that head is in the evidence.");
        }

        return delta.Earlier.FirstOrDefault(r => r.Review.Verdict != Core.ReviewVerdict.Approve) is { } open
            ? new(ReviewRule, $"The review read only the part since an earlier head, and the earlier review of {open.Head} said {open.Review.Verdict}, not Approve.")
            : null;
    }

    /// <summary>The rule id of the warning that the base commit has failing tests (ADR 0162).</summary>
    public const string BaseRedRule = "baseRed";

    /// <summary>The rule id of the warning that tests passed only on a rerun (ADR 0189).</summary>
    public const string FlakyRule = "tests.flaky";

    /// <summary>The rule id of the warning about tests that fail on the base as well.</summary>
    public const string BaseFailingRule = "tests.base-failing";

    /// <summary>The failed tests of the branch: those the base does not have, and those it has too.</summary>
    public sealed record FailureSplit(IReadOnlyList<string> New, IReadOnlyList<string> OnBase);

    /// <summary>For a diff-scoped command: " in the projects both runs tested: a, b" (ADR 0185); empty otherwise.</summary>
    private static string CountedIn(TestFacts tests) =>
        tests.CountedProjects is { Count: > 0 } projects ? $" in the projects both runs tested ({string.Join(", ", projects)})" : string.Empty;

    /// <summary>
    /// The failed tests as one line for a finding: each name with the first line of its failure message, up to
    /// <see cref="MaxNamesInMessage"/> tests and "and N more" after. <paramref name="names"/> are the tests to name (the new
    /// failures); null names every failed test the branch's reports gave. Null when no name can be read, so the finding keeps its short text.
    /// </summary>
    public static string? FailedList(IReadOnlyList<string>? names, TestFacts tests)
    {
        ArgumentNullException.ThrowIfNull(tests);
        var details = tests.FailedDetailsAfter ?? [];
        List<FailedTestDetail> entries = names is not null
            ? [.. names.Select(n => details.FirstOrDefault(d => string.Equals(d.Name, n, StringComparison.Ordinal)) ?? new FailedTestDetail(n, string.Empty))]
            : [.. details.Where(d => !tests.FlakyTests.Contains(d.Name, StringComparer.Ordinal))];
        if (entries.Count == 0 && names is null)
        {
            // The reports gave no details (issue 686), but the gate log names the tests that failed again.
            entries = [.. NamesFromLog(tests.Log).Select(n => new FailedTestDetail(n, string.Empty))];
        }

        if (entries.Count == 0)
        {
            return null;
        }

        var shown = entries.Take(MaxNamesInMessage).Select(e => e.Message.Length > 0 ? $"{e.Name} ({e.Message})" : e.Name);
        var text = string.Join(entries.Any(e => e.Message.Length > 0) ? "; " : ", ", shown);
        return entries.Count > MaxNamesInMessage ? $"{text} and {entries.Count - MaxNamesInMessage} more" : text;
    }

    /// <summary>
    /// The tests the gate log of the branch's run says failed again and stand (the rerun line of gate-head), split at the commas
    /// outside brackets so a theory case with arguments stays whole. Empty when the log has no such line.
    /// </summary>
    public static IReadOnlyList<string> NamesFromLog(string? log)
    {
        const string Marker = "failed tests failed again: the failure stands: ";
        foreach (var line in (log ?? string.Empty).Split('\n'))
        {
            var trimmed = line.TrimEnd('\r', ' ');
            if (!trimmed.StartsWith("== gate-head:", StringComparison.Ordinal) || trimmed.IndexOf(Marker, StringComparison.Ordinal) is not (>= 0 and var at))
            {
                continue;
            }

            var list = trimmed[(at + Marker.Length)..].TrimEnd('.');
            var result = new List<string>();
            var depth = 0;
            var start = 0;
            for (var i = 0; i < list.Length; i++)
            {
                if (list[i] is '(' or '[')
                {
                    depth++;
                }
                else if (list[i] is ')' or ']')
                {
                    depth = Math.Max(0, depth - 1);
                }
                else if (list[i] == ',' && depth == 0)
                {
                    result.Add(list[start..i].Trim());
                    start = i + 1;
                }
            }

            result.Add(list[start..].Trim());
            return [.. result.Where(n => n.Length > 0).Distinct(StringComparer.Ordinal)];
        }

        return [];
    }

    /// <summary>Null when no comparison can be made: no build, the failed names of a side are unknown, or the branch names none.</summary>
    public static FailureSplit? SplitFailures(TestFacts tests)
    {
        ArgumentNullException.ThrowIfNull(tests);
        if (!tests.BuildSucceeded || tests.FailedTestsBefore is not { } before || tests.FailedTestsAfter is not { Count: > 0 } after)
        {
            return null;
        }

        var onBase = new HashSet<string>(before, StringComparer.Ordinal);
        var failed = after.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new FailureSplit([.. failed.Where(n => !onBase.Contains(n))], [.. failed.Where(onBase.Contains)]);
    }

    /// <summary>The rule of a branch test run that was cut off. It is not <c>tests.pass</c>: nothing failed, the run did not finish.</summary>
    public const string TestsCutOffRule = "tests.cut-off";

    /// <summary>What the gate says about a cut-off run. The pool reads the first sentence to tell it from a task defect.</summary>
    public const string TestsCutOffMessage =
        "The test run on the branch did not finish: the test command ended without complete results (stopped, killed or crashed), again on the same commit. "
        + "Its test count says nothing about the change. See the gate log.";

    /// <summary>The size limits of a whole task with this many slices, and the multiplier used.</summary>
    public sealed record TaskSizeLimits(int MaxFilesChanged, int MaxSourceLinesChanged, int Multiplier);

    /// <summary>
    /// The per-task size limits times the slice count, the multiplier capped at <c>gate.maxSliceMultiplier</c>
    /// (at least 1). A task without a plan has one slice and keeps the plain limits.
    /// </summary>
    public static TaskSizeLimits SizeLimits(GateConfig gate, int slices)
    {
        ArgumentNullException.ThrowIfNull(gate);
        var limits = GateLimitResolver.Resolve(null, gate, slices: slices);
        return new TaskSizeLimits(limits.MaxFilesChanged, limits.MaxSourceLinesChanged, limits.Multiplier);
    }

    // Stylesheets and their preprocessor sources: nothing a test could check.
    private static readonly string[] StyleExtensions = [".css", ".scss", ".sass", ".less"];

    private static bool IsCssOrDoc(string path, IReadOnlyList<string> docPaths)
    {
        var normalized = GlobMatcher.Normalize(path);
        return StyleExtensions.Any(e => normalized.EndsWith(e, StringComparison.OrdinalIgnoreCase))
            || GlobMatcher.IsMatch(path, docPaths);
    }

    // Each counted file with its lines, the biggest first, so a person sees what to cut.
    private static string CountedLines(IReadOnlyList<FileChange> counted)
    {
        var ordered = counted.OrderByDescending(c => c.AddedLines + c.RemovedLines).ThenBy(c => c.Path, StringComparer.Ordinal).ToList();
        var shown = string.Join(", ", ordered.Take(MaxNamesInMessage).Select(c => $"{GlobMatcher.Normalize(c.Path)} {c.AddedLines + c.RemovedLines}"));
        return ordered.Count > MaxNamesInMessage ? $"{shown} and {ordered.Count - MaxNamesInMessage} more" : shown;
    }

    private static string Names(IReadOnlyList<string> paths)
    {
        var shown = string.Join(", ", paths.Take(MaxNamesInMessage));
        return paths.Count > MaxNamesInMessage ? $"{shown} and {paths.Count - MaxNamesInMessage} more" : shown;
    }
}
