using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

/// <summary>Collects the facts the merge gate decides on.</summary>
public interface IGateFactsCollector
{
    Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct);
}

/// <summary>
/// Builds and tests the base commit and the branch commit in fresh worktrees of their own (never the
/// agent's worktree, which may hold files the agent did not commit) and reads the diff from git.
/// </summary>
public sealed partial class GateFactsCollector(GitClient git, AutopilotConfig config, string worktreeRoot) : IGateFactsCollector
{
    private const int MaxLogCharsPerStep = 20_000;

    /// <summary>Overrides <c>gate.commandTimeoutMinutes</c> (doctor does). Null reads the project's setting.</summary>
    public TimeSpan? CommandTimeoutOverride { get; init; }

    /// <summary>How long one gate command may take: <c>gate.commandTimeoutMinutes</c>, default 30.</summary>
    public TimeSpan CommandTimeout => CommandTimeoutOverride ?? config.Gate.CommandTimeout();

    /// <summary>
    /// Set on top of the clean <see cref="ChildEnvironment"/> for build and test runs: English output,
    /// no build servers that hold files open.
    /// </summary>
    public static IReadOnlyDictionary<string, string?> CommandEnvironment { get; } = new Dictionary<string, string?>
    {
        ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        ["DOTNET_NOLOGO"] = "1",
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["MSBUILDDISABLENODEREUSE"] = "1",
        ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
        ["UseSharedCompilation"] = "false",
    };

    /// <summary>Starts the build and test commands when <c>sandbox.runAs</c> is not set. Null: the current user (<see cref="DefaultProcessLauncher"/>).</summary>
    public IProcessLauncher? Launcher { get; init; }

    /// <summary>Makes the launcher for <c>sandbox.runAs</c> (the account name). Null: <see cref="RunAsProcessLauncher"/> with Windows Credential Manager.</summary>
    public Func<string, IProcessLauncher>? RunAsLauncherFactory { get; init; }

    private IProcessLauncher CommandLauncher =>
        config.Sandbox?.RunAs is { } account && !string.IsNullOrWhiteSpace(account)
            ? (RunAsLauncherFactory ?? (name => new RunAsProcessLauncher(name, new CredentialStore())))(account)
            : Launcher ?? DefaultProcessLauncher.Instance;

    /// <summary>Runs one build or test command through the launcher the project's sandbox setting picks.</summary>
    private Task<ProcessResult> Shell(string command, string workingDirectory, CancellationToken ct) =>
        CommandLauncher.RunShellAsync(new ShellLaunch(command, workingDirectory, CommandTimeout, CommandEnvironment, config.PassEnvironment), ct);

    public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
    {
        var changes = await git.GetChangesAsync(baseCommit, headCommit, ct).ConfigureAwait(false);
        var log = new StringBuilder();

        CheckoutRun before, after;
        if (NarrowScope)
        {
            // The branch runs first: its project files decide which test projects the base runs too, so the
            // test counts of both sides cover the same projects.
            after = await BuildAndTestCommitAsync(workItemId, "gate-head", headCommit, log, ct,
                planner: root => PlanFor(root, changes), changedPaths: ChangedPaths(changes)).ConfigureAwait(false);
            ThrowIfTimedOut(after, "the branch", log);
            before = await FailedOnlyBaseAsync(workItemId, baseCommit, after, log, ct, after.Plan).ConfigureAwait(false)
                ?? await BaseAsync(workItemId, baseCommit, log, ct, after.Plan).ConfigureAwait(false);
            ThrowIfTimedOut(before, "the base", log);
        }
        else
        {
            log.AppendLine(TestPlan.Full.Description);
            // The branch runs first, so a failed branch run can limit the base run to the failing tests. A run that went on after
            // its tests ended (the pool died, the gate started again) finds the result of the same head commit in the cache and
            // does not run the tests again (task 1001).
            after = await ReusedHeadAsync(headCommit, log, ct).ConfigureAwait(false)
                ?? await BuildAndTestCommitAsync(workItemId, "gate-head", headCommit, log, ct, changedPaths: ChangedPaths(changes)).ConfigureAwait(false);
            ThrowIfTimedOut(after, "the branch", log);
            before = await FailedOnlyBaseAsync(workItemId, baseCommit, after, log, ct, null).ConfigureAwait(false)
                ?? await BaseAsync(workItemId, baseCommit, log, ct).ConfigureAwait(false);
            ThrowIfTimedOut(before, "the base", log);
        }

        var cutOff = IsCutOff(after);
        if (cutOff)
        {
            log.AppendLine("== gate-head: the test command failed, but its result files name no failed test: the run was cut off (stopped, killed or crashed). Its test count is not compared with the base.");
        }
        else if (!after.FromCache)
        {
            await StoreHeadAsync(headCommit, after, log, ct).ConfigureAwait(false);
        }

        var newTestsOnBase = await RunNewTestsOnBaseAsync(workItemId, baseCommit, headCommit, changes, log, ct).ConfigureAwait(false);

        // A base whose own tests fail hides regressions in them: say so in the log, the report and the Inbox (ADR 0162).
        var baseRed = before.BuildSucceeded && before.Counts.Found && before.Counts.Failed > 0
            ? new BaseRedFact(baseCommit, before.Counts.Failed, before.Counts.FailedNames ?? [])
            : null;
        if (baseRed is not null)
        {
            log.AppendLine($"== gate-base ({Short(baseCommit)}): {baseRed.Message}");
        }

        // A command that picks its projects from the diff is compared only in the projects both runs tested (ADR 0185).
        var shared = DiffDependent ? SharedProjects(before.Counts, after.Counts) : [];
        var compareShared = shared.Count > 0;
        IReadOnlyList<string> ciFilters = [];
        string? baseSource = null;
        if (CiScope)
        {
            // ADR 0236: the gate says which filter it used and where the base result came from.
            ciFilters = after.Plan?.TestFilters.Select(f => $"{f.Key}: {f.Value}").Order(StringComparer.Ordinal).ToList() ?? [];
            baseSource = before.BaseSource ?? FreshSource;
            log.AppendLine($"== gate-ci: test filter: {(ciFilters.Count == 0 ? "none (" + (after.Plan?.Description ?? "no plan") + ")" : string.Join("; ", ciFilters))}");
            log.AppendLine($"== gate-ci: base result from {baseSource}");
        }

        var tests = new TestFacts(
            BuildSucceeded: after.BuildSucceeded,
            TestsSucceeded: after.BuildSucceeded && after.TestsSucceeded,
            TestCountBefore: compareShared ? shared.Sum(p => before.Counts.ProjectTotals![p]) : before.Counts.Total,
            TestCountAfter: compareShared ? shared.Sum(p => after.Counts.ProjectTotals![p]) : after.Counts.Total,
            // A filtered base run carries no counts: its skip count is unknown, so nothing counts as newly skipped.
            SkipsAdded: before.BaseSource == FilteredSource ? 0 : Math.Max(0, after.Counts.Skipped - before.Counts.Skipped),
            Log: log.ToString(),
            TestCountsKnown: before.Counts.Found && after.Counts.Found)
        {
            TestsCutOff = cutOff,
            CountsNotComparable = DiffDependent && !compareShared
                ? "the test command picks its projects from the diff, so the base and the branch tested different project sets, and the test reports name no project both runs tested"
                : null,
            CountedProjects = compareShared ? shared : null,
            Waited = before.Waited,
            WaitStarted = before.WaitStarted,
            TestNamesBefore = before.TestNames,
            TestNamesAfter = after.TestNames,
            ReportedTestsAfter = after.Counts.Reported,
            FailedTestsBefore = before.Counts.FailedNames,
            FailedTestsAfter = after.Counts.FailedNames,
            FailedDetailsAfter = after.Counts.FailedDetails,
            // A cut-off run names only the tests it reached, so nothing can be said about added or removed ones.
            AddedTests = cutOff || DiffDependent ? null : Without(after.TestNames, before.TestNames),
            RemovedTests = cutOff || DiffDependent ? null : Without(before.TestNames, after.TestNames),
            NewTestsOnBase = newTestsOnBase,
            FlakyTests = after.FlakyTests ?? [],
            UncoveredProjects = after.Plan?.UncoveredProjects ?? [],
            BaseRed = baseRed,
            TestFilters = ciFilters,
            BaseResultSource = baseSource,
        };
        if (after.Plan?.NoTestNote is { } note)
        {
            log.AppendLine($"== gate-head: {note}: the tests that ran do not cover them");
        }

        return new GateInput(changes, tests, evidence);
    }

    /// <summary>The projects the reports of both runs name, sorted; empty when either run names none.</summary>
    private static IReadOnlyList<string> SharedProjects(TrxCounts before, TrxCounts after) =>
        before.ProjectTotals is { } b && after.ProjectTotals is { } a
            ? [.. b.Keys.Where(a.ContainsKey).Order(StringComparer.Ordinal)]
            : [];

    private static IReadOnlyList<string> ChangedPaths(IReadOnlyList<FileChange> changes) =>
        [.. changes.SelectMany(c => c.OldPath is null ? [c.Path] : new[] { c.Path, c.OldPath }).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The names in <paramref name="names"/> and not in <paramref name="other"/>, sorted; null when either side is unknown.</summary>
    private static IReadOnlyList<string>? Without(IReadOnlyList<string>? names, IReadOnlyList<string>? other) =>
        names is null || other is null ? null : [.. names.Except(other, StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Runs the test classes the branch added or changed on the base commit, in a worktree of its own
    /// (<c>@gate-basetests-&lt;id&gt;</c>): only those test files are copied in from the head, built, and run with a filter
    /// limited to their classes. The result decides <c>evidence.test-change</c> (ADR 0191). Returns an empty list for a .NET
    /// stack when the changed test files declare no test class (so the gate can reject), and null when the base run was not
    /// possible: another stack, a file that could not be read, no worktree, a failed setup, a timeout, a crash or a run
    /// without results. Only a build that failed on the base is recorded as DoesNotBuildOnBase. Never throws except for a
    /// cancellation the caller asked for.
    /// </summary>
    private async Task<IReadOnlyList<BaseTestResult>?> RunNewTestsOnBaseAsync(string workItemId, string baseCommit, string headCommit,
        IReadOnlyList<FileChange> changes, StringBuilder log, CancellationToken ct)
    {
        IReadOnlyList<ChangedTestFile> files;
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var change in changes.Where(c => c.Kind != FileChangeKind.Deleted && ChangedTests.IsTestFile(c.Path)))
            {
                try
                {
                    contents[change.Path] = await git.ReadFileAtAsync(headCommit, change.Path, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A file that cannot be read is left out, as ChangedTests does for null content.
                }
            }

            files = ChangedTests.Find(changes, p => contents.GetValueOrDefault(p));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.AppendLine($"== gate-basetests: skipped, the new test files could not be read: {ex.Message}");
            return null;
        }

        if (files.Count == 0)
        {
            // The test files were read and none declares a test class (a helper, a data file, a comment). For a .NET stack that is
            // a fact the gate judges, so the list is empty; for another stack, or with no changed test file at all, the run is not possible.
            return IsDotnetTest(config.Commands.Test)
                && changes.Any(c => c.Kind != FileChangeKind.Deleted && c.AddedLines > 0 && GlobMatcher.IsMatch(c.Path, config.Gate.TestPaths))
                ? []
                : null;
        }

        var classes = files.SelectMany(f => f.ClassNames.Select(c => (File: f.Path, Class: c))).ToList();
        IReadOnlyList<BaseTestResult> All(BaseTestOutcome outcome) => classes.Select(c => new BaseTestResult(c.Class, c.File, outcome)).ToList();

        var path = Path.Combine(worktreeRoot, InternalName(workItemId, "gate-basetests"));
        var created = false;
        try
        {
            if (Directory.Exists(path))
            {
                await git.RemoveWorktreeAsync(path, ct).ConfigureAwait(false);
            }

            await git.AddDetachedWorktreeAsync(path, baseCommit, ct).ConfigureAwait(false);
            created = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.AppendLine($"== gate-basetests: skipped, the base worktree could not be made: {ex.Message}");
            return null;
        }

        string? results = null;
        try
        {
            foreach (var file in files)
            {
                var target = Path.GetFullPath(Path.Combine(path, file.Path));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, contents[file.Path]);
            }

            log.AppendLine($"== gate-basetests ({Short(baseCommit)}): {files.Count} new or changed test file(s) from {Short(headCommit)} copied onto the base: {string.Join(", ", files.Select(f => f.Path))}");
            if (!string.IsNullOrWhiteSpace(config.Commands.Setup))
            {
                var setup = await Tracked("gate-basetests", "setup", config.Commands.Setup, () => SetupStep.RunAsync(config.Commands.Setup, path, SetupCacheFolder, CommandTimeout, CommandEnvironment, config.PassEnvironment, ct), SetupEnd).ConfigureAwait(false);
                if (!setup.Skipped)
                {
                    log.AppendLine($"== gate-basetests setup: {config.Commands.Setup}");
                    AppendLog(log, setup.Result!);
                    if (!setup.Ok)
                    {
                        log.AppendLine("== gate-basetests: the setup failed on the base, so the run was not possible");
                        return null;
                    }
                }
            }

            log.AppendLine($"== gate-basetests: {config.Commands.Build}");
            var build = await Tracked("gate-basetests", "build", config.Commands.Build, () => Shell(config.Commands.Build, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, build);
            if (build.TimedOut)
            {
                log.AppendLine("== gate-basetests: the build timed out on the base, so the run was not possible");
                return null;
            }

            if (!build.Succeeded)
            {
                return All(BaseTestOutcome.DoesNotBuildOnBase);
            }

            results = Path.Combine(worktreeRoot, InternalName(workItemId, "gate-basetests-trx-" + Guid.NewGuid().ToString("N")[..8]));
            DeleteFolder(results);
            Directory.CreateDirectory(results);
            // Namespace-qualified and ending in ".", so a short helper name cannot match unrelated tests.
            var filter = string.Join('|', files.SelectMany(f => f.QualifiedClassNames).Distinct(StringComparer.Ordinal).Select(c => "FullyQualifiedName~" + c + "."));
            var plain = IsDotnetTest(config.Commands.Test) ? config.Commands.Test.Trim() : "dotnet test";
            var command = TrxTestCounts.WithTrxLogger($"{plain} --filter \"{filter}\"", results)!;
            log.AppendLine($"== gate-basetests: {command}");
            var started = DateTime.UtcNow.AddSeconds(-2);
            var test = await Tracked("gate-basetests", "test", command, () => Shell(command, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, test);
            if (test.TimedOut)
            {
                log.AppendLine("== gate-basetests: the test run timed out on the base, so the run was not possible");
                return null;
            }

            var counts = ReadCounts(results, started, log);
            var failed = TrxTestCounts.FailedTests(results, started);
            if (failed.Count == 0 && (!counts.Found || !test.Succeeded))
            {
                // No result, or a failed run that names no failed test (crash, nothing found): nothing can be said.
                log.AppendLine("== gate-basetests: the base run gave no usable result, so the run was not possible");
                return null;
            }

            return classes
                .Select(c => new BaseTestResult(c.Class, c.File,
                    failed.Any(n => n.StartsWith(c.Class + ".", StringComparison.Ordinal) || n.Contains("." + c.Class + ".", StringComparison.Ordinal))
                        ? BaseTestOutcome.FailsOnBase
                        : BaseTestOutcome.PassesOnBase))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.AppendLine($"== gate-basetests: the step failed, so the run was not possible: {ex.Message}");
            return null;
        }
        finally
        {
            if (results is not null)
            {
                DeleteFolder(results);
            }

            if (created)
            {
                try
                {
                    await git.RemoveWorktreeAsync(path, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.AppendLine($"== gate-basetests: the worktree could not be removed: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Whether the branch's test run ended without complete results (ADR 0052): the test command failed, yet the result
    /// files it left name no failed test. A run that fails without a failed test did not finish: it was stopped, killed or
    /// its test process crashed. Only result files that were found are trusted for this; a test command that left no
    /// report at all fails as before.
    /// </summary>
    public static bool IsCutOff(CheckoutRun after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (!after.BuildSucceeded || after.TestsSucceeded || after.Test is null || after.Test.TimedOut || after.SetupFailed)
        {
            return false;
        }

        return after.Counts.Found && after.Counts.Failed == 0;
    }

    /// <summary>
    /// A build, setup or test command that ran out of its time says nothing about the change: the machine was too slow. The gate
    /// stops here, so there is no test result to judge and no count to compare, and the pool treats it as an infrastructure stop.
    /// </summary>
    private void ThrowIfTimedOut(CheckoutRun run, string what, StringBuilder log)
    {
        if (run.Build is { TimedOut: true } || run.Test is { TimedOut: true })
        {
            var message = GateTimeout.Message(CommandTimeout, what);
            log.AppendLine(message);
            throw new GateTimedOutException(message, log.ToString());
        }
    }

    /// <summary>
    /// Internal folder names start with '@', which work item ids may not contain, so they can never
    /// collide with an agent worktree named after an id.
    /// </summary>
    public static string InternalName(string workItemId, string label) => $"@{label}-{workItemId}";

    /// <summary>
    /// Folder for cached base-commit results (<c>.autopilot/out/cache/gate-base/</c>). Null turns the cache off.
    /// </summary>
    public string? BaseCacheFolder { get; init; }

    /// <summary>Where successful setup runs are remembered by lock file hash; null runs setup every time.</summary>
    public string? SetupCacheFolder { get; init; }

    /// <summary>Part of the cache key, so a new tool version never reuses an old result.</summary>
    public string ToolVersion { get; init; } = DefaultToolVersion;

    public static string DefaultToolVersion { get; } =
        typeof(GateFactsCollector).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(GateFactsCollector).Assembly.GetName().Version?.ToString()
        ?? "unknown";

    /// <summary>
    /// The cache key for a base result: SHA-256 over the tree (the files) of the base, the build and test
    /// command lines (with the end-to-end marker, see TestKeyFor) and the tool version. Changing any of them gives a new key, so an old result is never
    /// reused for it. The tree, not the commit: a merge commit whose files equal a branch the gate already
    /// checked has the same key, so the next task's base is not built again.
    /// </summary>
    public static string BaseCacheKey(string tree, string buildCommand, string testCommand, string toolVersion)
    {
        var text = string.Join("\n", "gate-base/v4", tree.Trim(), buildCommand.Trim(), testCommand.Trim(), toolVersion.Trim());
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    /// <summary>
    /// True when the project's own test command picks its projects from the diff (<c>nx affected</c>, a turbo <c>...[ref]</c> filter,
    /// <c>--changedSince</c>). Its result depends on more than the tree, so no result of it is cached or reused as a base, and the
    /// test counts of the base and the branch are not compared (ADR 0176).
    /// </summary>
    public static bool IsDiffDependent(string testCommand) => DiffDependentCommand().IsMatch(testCommand);

    [GeneratedRegex(@"\bnx\s+(affected\b|.*--affected\b)|--affected\b|\bturbo\b.*(\.\.\.\[|\[[^\]\s]+\]\.\.\.|--affected\b)|--changedSince\b|--onlyChanged\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DiffDependentCommand();

    private bool DiffDependent => IsDiffDependent(config.Commands.Test);

    /// <summary>True for gate.scope "affected" and "ci": the branch is planned first and only some test projects run.</summary>
    private bool NarrowScope => config.Gate.Scope is GateScopes.Affected or GateScopes.Ci;

    private bool CiScope => string.Equals(config.Gate.Scope, GateScopes.Ci, StringComparison.Ordinal);

    private string TestKey(TestPlan? plan) => TestKeyFor(config.Commands.Test, plan);

    /// <summary>
    /// The test part of the cache key. An affected run counts only some projects, so the projects are part of it, and so is
    /// whether end-to-end classes ran in it (ADR 0165): a base made with them has more tests than a branch made without.
    /// </summary>
    public static string TestKeyFor(string testCommand, TestPlan? plan) =>
        plan is { BuildOnly: true } ? testCommand + " #build-only"
        : plan is { IsAffected: true } ? testCommand + " #affected: " + string.Join(",", plan.TestProjects) + (plan.UnfilteredTestProjects.Count > 0 ? " #e2e" : "")
            + (plan.TestFilters.Count > 0 ? " #ci: " + string.Join(";", plan.TestFilters.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "=" + f.Value)) : "")
        : testCommand;

    private const string FreshSource = "a fresh run of this gate";
    private const string FilteredSource = "a run of only the branch's failing tests on the base";
    private const string SharedSource = "the run of another task for the same base";
    private static string CacheSource(string tree) => $"the cache for base tree {tree[..Math.Min(12, tree.Length)]}";

    /// <summary>Most failed head tests the base is asked about one by one; more than this runs the full base.</summary>
    public const int MaxFailedOnlyBaseTests = 50;

    /// <summary>
    /// After a failed branch run: runs only the failing tests on the base, so the gate can tell new failures from old ones without
    /// the full base suite (9 to 22 minutes). Returns null when the full base must be used instead: the branch run did not fail
    /// in named tests, the run was cut off, the command is not a harness-reported dotnet test, a base result is cached or being
    /// made by another task (no test runs then anyway), the filtered run gave no usable result, or every failing test also fails
    /// on the base (the gate would pass under ADR 0130, so its verdict needs the full counts). The result is never cached, and
    /// carries no counts, so no count is compared.
    /// </summary>
    private async Task<CheckoutRun?> FailedOnlyBaseAsync(string workItemId, string baseCommit, CheckoutRun head, StringBuilder log, CancellationToken ct, TestPlan? plan)
    {
        var names = head.Counts.FailedNames;
        if (!head.BuildSucceeded || head.TestsSucceeded || head.SetupFailed || head.Test is null || head.Test.TimedOut || IsCutOff(head)
            || names is not { Count: > 0 } || names.Count > MaxFailedOnlyBaseTests
            || DiffDependent || !IsDotnetTest(config.Commands.Test) || !UsesHarnessTrx())
        {
            return null;
        }

        var affected = plan is { IsAffected: true };
        if (BaseCacheFolder is not null)
        {
            var testKey = TestKey(affected ? plan : null);
            var tree = await git.GetTreeAsync(baseCommit, ct).ConfigureAwait(false);
            var file = CacheFile(tree, testKey);
            if (BaseRuns.ContainsKey(file) || FromCache(file, tree, testKey, baseCommit, new StringBuilder()) is not null)
            {
                return null;
            }
        }

        var command = TrxTestCounts.RetryCommand(config.Commands.Test, names);
        if (command is null)
        {
            return null;
        }

        var path = Path.Combine(worktreeRoot, InternalName(workItemId, "gate-base"));
        string? results = null;
        var created = false;
        try
        {
            if (Directory.Exists(path))
            {
                await git.RemoveWorktreeAsync(path, ct).ConfigureAwait(false);
            }

            await git.AddDetachedWorktreeAsync(path, baseCommit, ct).ConfigureAwait(false);
            created = true;
            log.AppendLine($"== gate-base ({Short(baseCommit)}): the branch run failed {names.Count} test(s), so the base runs only these tests, not the full suite: {string.Join(", ", names)}");
            if (!string.IsNullOrWhiteSpace(config.Commands.Setup))
            {
                var setup = await Tracked("gate-base", "setup", config.Commands.Setup, () => SetupStep.RunAsync(config.Commands.Setup, path, SetupCacheFolder, CommandTimeout, CommandEnvironment, config.PassEnvironment, ct), SetupEnd).ConfigureAwait(false);
                if (!setup.Skipped)
                {
                    AppendLog(log, setup.Result!);
                    if (!setup.Ok)
                    {
                        return null;
                    }
                }
            }

            log.AppendLine($"== gate-base: {config.Commands.Build}");
            var build = await Tracked("gate-base", "build", config.Commands.Build, () => Shell(config.Commands.Build, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, build);
            if (!build.Succeeded)
            {
                return null;
            }

            results = Path.Combine(worktreeRoot, InternalName(workItemId, "gate-base-trx-" + Guid.NewGuid().ToString("N")[..8]));
            DeleteFolder(results);
            Directory.CreateDirectory(results);
            var filtered = TrxTestCounts.WithTrxLogger(command, results) ?? command;
            log.AppendLine($"== gate-base: {filtered}");
            var started = DateTime.UtcNow.AddSeconds(-2);
            var test = await Tracked("gate-base", "test", filtered, () => Shell(filtered, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, test);
            if (test.TimedOut)
            {
                return null;
            }

            var failedOnBase = TrxTestCounts.FailedTests(results, started);
            if (failedOnBase.Count == 0 && !test.Succeeded)
            {
                // A failed run that names no failed test (crash): nothing can be said.
                return null;
            }

            if (names.All(n => failedOnBase.Contains(n)))
            {
                log.AppendLine("== gate-base: every failing test also fails on the base, so the full base suite runs for the verdict");
                return null;
            }

            log.AppendLine($"== gate-base: ran only the failing tests; {names.Count(n => !failedOnBase.Contains(n))} of {names.Count} pass on the base, so they are new. The full base suite was not run, its test count is not known, and the result is not cached.");
            return new CheckoutRun(true, failedOnBase.Count == 0, TrxCounts.None with { FailedNames = [.. failedOnBase.Order(StringComparer.Ordinal)] },
                build, test, filtered) { BaseSource = FilteredSource };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.AppendLine($"== gate-base: the filtered run of the failing tests did not work, so the full base suite runs: {ex.Message}");
            return null;
        }
        finally
        {
            if (results is not null)
            {
                DeleteFolder(results);
            }

            if (created)
            {
                try
                {
                    await git.RemoveWorktreeAsync(path, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.AppendLine($"== gate-base: the worktree could not be removed: {ex.Message}");
                }
            }
        }
    }

    /// <summary>The base commit's facts: from the cache when a matching entry exists, otherwise built and tested.</summary>
    private async Task<CheckoutRun> BaseAsync(string workItemId, string baseCommit, StringBuilder log, CancellationToken ct, TestPlan? plan = null)
    {
        var affected = plan is { IsAffected: true };
        if (BaseCacheFolder is null || DiffDependent)
        {
            return (await BuildAndTestCommitAsync(workItemId, "gate-base", baseCommit, log, ct, fixedPlan: affected ? plan : null).ConfigureAwait(false)) with { BaseSource = FreshSource };
        }

        var testKey = TestKey(affected ? plan : null);
        var tree = await git.GetTreeAsync(baseCommit, ct).ConfigureAwait(false);
        var file = CacheFile(tree, testKey);
        if (FromCache(file, tree, testKey, baseCommit, log) is { } hit)
        {
            return hit with { BaseSource = CacheSource(tree) };
        }

        // Several tasks often reach the gate with the same base at the same time: one builds and tests it, the
        // others wait for that result instead of running the same suite next to it (D-035).
        var mine = new TaskCompletionSource<CheckoutRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = BaseRuns.GetOrAdd(file, mine.Task);
        if (running != mine.Task)
        {
            log.AppendLine($"== gate-base ({Short(baseCommit)}): another task is building and testing the same base; waiting for its result");
            GateProgress.Current?.Note($"gate-base ({Short(baseCommit)}) waiting for another task's build and test of the same base");
            // The time spent here is another task's work, not this gate's: it is measured so that it is shown as waiting
            // and left out of the task's hour budget (ADR 0052).
            var waitStarted = Clock.GetUtcNow();
            var waited = TimeSpan.Zero;
            try
            {
                CheckoutRun shared;
                try
                {
                    shared = await running.WaitAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    waited = Clock.GetUtcNow() - waitStarted;
                    log.AppendLine($"-> waited {WaitText(waited)} for the other task (not this gate's own time)");
                    GateProgress.Current?.Note($"gate-base ({Short(baseCommit)}) waited {WaitText(waited)} for the other task");
                }

                shared = shared with { Waited = waited, WaitStarted = waitStarted };
                if (shared.Build is { TimedOut: true } || shared.Test is { TimedOut: true })
                {
                    // The same base timed out for the other task: running it again here would use up another timeout for nothing.
                    return shared with { BaseSource = SharedSource };
                }

                if (shared.BuildSucceeded && shared.Counts.Found)
                {
                    log.AppendLine($"-> shared: build ok, tests {(shared.TestsSucceeded ? "passed" : "failed")}, {shared.Counts.Total} tests, {shared.Counts.Skipped} skipped, {shared.Counts.Failed} failed");
                    return shared with { Build = null, Test = null, FromCache = true, BaseSource = SharedSource };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // The other run failed or was stopped: this task runs the base itself below.
            }

            var own = await BuildAndTestCommitAsync(workItemId, "gate-base", baseCommit, log, ct, fixedPlan: affected ? plan : null).ConfigureAwait(false);
            return own with { Waited = waited, WaitStarted = waitStarted, BaseSource = FreshSource };
        }

        try
        {
            // A run that finished between the cache read above and this point has stored its result already.
            if (FromCache(file, tree, testKey, baseCommit, log) is { } late)
            {
                mine.SetResult(late);
                return late with { BaseSource = CacheSource(tree) };
            }

            var run = await BuildAndTestCommitAsync(workItemId, "gate-base", baseCommit, log, ct, fixedPlan: affected ? plan : null).ConfigureAwait(false);
            Store(tree, testKey, run, "base", log);
            mine.SetResult(run);
            return run with { BaseSource = FreshSource };
        }
        catch (Exception ex)
        {
            mine.TrySetException(ex);
            throw;
        }
        finally
        {
            BaseRuns.TryRemove(new KeyValuePair<string, Task<CheckoutRun>>(file, mine.Task));
        }
    }

    /// <summary>
    /// The cached test result of this exact head commit, when an earlier gate run of it finished its build and tests and passed.
    /// Only a result stored for this commit counts (a base result of an equal tree does not), and only a passing one: a failed
    /// head is run again, as the reruns of flaky tests expect. Null when there is none.
    /// </summary>
    private async Task<CheckoutRun?> ReusedHeadAsync(string headCommit, StringBuilder log, CancellationToken ct)
    {
        if (BaseCacheFolder is null || DiffDependent)
        {
            return null;
        }

        var tree = await git.GetTreeAsync(headCommit, ct).ConfigureAwait(false);
        var testKey = TestKey(null);
        var file = CacheFile(tree, testKey);
        if (ReadCache(file) is not { BuildSucceeded: true, TestsSucceeded: true } cached || cached.HeadCommit != headCommit)
        {
            return null;
        }

        var hit = FromCache(file, tree, testKey, headCommit, log, "gate-head");
        if (hit is not null)
        {
            GateProgress.Current?.Note($"gate-head ({Short(headCommit)}) reused the cached build and test result of the same head commit; the tests were not run again");
        }

        return hit;
    }

    private CheckoutRun? FromCache(string file, string tree, string testKey, string baseCommit, StringBuilder log, string label = "gate-base")
    {
        var cached = ReadCache(file);
        if (cached is null
            || cached.Tree != tree
            || cached.Build != config.Commands.Build.Trim()
            || cached.Test != testKey.Trim()
            || cached.ToolVersion != ToolVersion)
        {
            return null;
        }

        var counts = new TrxCounts(cached.TrxFiles, cached.Total, cached.Skipped, cached.Failed) { Names = cached.TestNames, FailedNames = cached.FailedNames };
        log.AppendLine($"== {label} ({Short(baseCommit)}): reused the cached result in {file} (made {cached.CreatedAt:u}); build and tests were not run again");
        log.AppendLine($"-> cached: build {(cached.BuildSucceeded ? "ok" : "failed")}, tests {(cached.TestsSucceeded ? "passed" : "failed")}, {counts.Total} tests, {counts.Skipped} skipped, {counts.Failed} failed");
        return new CheckoutRun(cached.BuildSucceeded, cached.TestsSucceeded, counts, null, null, config.Commands.Test, FromCache: true);
    }

    /// <summary>Base runs in progress in this process, by cache file, so tasks with the same base share one.</summary>
    private static readonly ConcurrentDictionary<string, Task<CheckoutRun>> BaseRuns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps the branch's result as a base result for its tree. When the branch is merged and nothing else came
    /// in between, the merge commit has this tree, so the next task's gate reuses it instead of building again.
    /// </summary>
    private async Task StoreHeadAsync(string headCommit, CheckoutRun run, StringBuilder log, CancellationToken ct)
    {
        if (BaseCacheFolder is null || DiffDependent)
        {
            return;
        }

        Store(await git.GetTreeAsync(headCommit, ct).ConfigureAwait(false), TestKey(run.Plan), run, "branch", log, headCommit);
    }

    private void Store(string tree, string testKey, CheckoutRun run, string what, StringBuilder log, string? headCommit = null)
    {
        // Only a complete result is kept: a failed build or uncounted tests may be a passing problem.
        if (!run.BuildSucceeded || !run.Counts.Found || run.Test is { TimedOut: true })
        {
            return;
        }

        var file = CacheFile(tree, testKey);
        var entry = new BaseCacheEntry(3, tree, config.Commands.Build.Trim(), testKey.Trim(), ToolVersion,
            run.BuildSucceeded, run.TestsSucceeded, run.Counts.Files, run.Counts.Total, run.Counts.Skipped, run.Counts.Failed, DateTimeOffset.UtcNow)
        { TestNames = run.Counts.Names, FailedNames = run.Counts.FailedNames, HeadCommit = headCommit };
        if (WriteCache(file, entry))
        {
            log.AppendLine($"-> {what} result cached in {file}");
        }
    }

    private string CacheFile(string tree, string testKey) =>
        Path.Combine(BaseCacheFolder!, BaseCacheKey(tree, config.Commands.Build, testKey, ToolVersion) + ".json");

    private static BaseCacheEntry? ReadCache(string file)
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<BaseCacheEntry>(File.ReadAllText(file), CacheJson) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool WriteCache(string file, BaseCacheEntry entry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(entry, CacheJson));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static readonly JsonSerializerOptions CacheJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static string Short(string commit) => commit[..Math.Min(12, commit.Length)];

    /// <summary>The clock the waiting time is measured with.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>"27 min" or "40 s": how long a gate waited, for the logs.</summary>
    public static string WaitText(TimeSpan waited) =>
        waited.TotalMinutes >= 1
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(int)Math.Round(waited.TotalMinutes)} min")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Max(0, (int)Math.Round(waited.TotalSeconds))} s");

    /// <summary>What the cache file holds.</summary>
    public sealed record BaseCacheEntry(
        int Version,
        string Tree,
        string Build,
        string Test,
        string ToolVersion,
        bool BuildSucceeded,
        bool TestsSucceeded,
        int TrxFiles,
        int Total,
        int Skipped,
        int Failed,
        DateTimeOffset CreatedAt)
    {
        /// <summary>The names of the tests that ran (ADR 0088); null when they were not readable.</summary>
        public IReadOnlyList<string>? TestNames { get; init; }

        /// <summary>The names of the failed tests; null when unknown, as in an entry written before they were stored.</summary>
        public IReadOnlyList<string>? FailedNames { get; init; }

        /// <summary>The head commit whose own gate run made this entry (task 1001); null for a base result and for an older entry.</summary>
        public string? HeadCommit { get; init; }
    }

    /// <summary>
    /// Builds and tests one commit in a fresh detached worktree of its own, the way the gate does: the
    /// configured build command, then the test command with a TRX logger into a folder only this run
    /// writes. <paramref name="name"/> and <paramref name="label"/> name the worktree. Doctor uses it too.
    /// </summary>
    public async Task<CheckoutRun> BuildAndTestCommitAsync(string name, string label, string commit, StringBuilder log, CancellationToken ct,
        Func<string, TestPlan>? planner = null, TestPlan? fixedPlan = null, IReadOnlyList<string>? changedPaths = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        var workItemId = name;
        var path = Path.Combine(worktreeRoot, InternalName(workItemId, label));
        if (Directory.Exists(path))
        {
            await git.RemoveWorktreeAsync(path, ct).ConfigureAwait(false);
        }

        await git.AddDetachedWorktreeAsync(path, commit, ct).ConfigureAwait(false);
        try
        {
            if (!string.IsNullOrWhiteSpace(config.Commands.Setup))
            {
                var setup = await Tracked(label, "setup", config.Commands.Setup, () => SetupStep.RunAsync(config.Commands.Setup, path, SetupCacheFolder, CommandTimeout, CommandEnvironment, config.PassEnvironment, ct), SetupEnd).ConfigureAwait(false);
                if (setup.Skipped)
                {
                    log.AppendLine($"== {label} setup skipped: unchanged since the last successful run (cache key {setup.Key[..12]}): {config.Commands.Setup}");
                }
                else
                {
                    log.AppendLine($"== {label} setup: {config.Commands.Setup}");
                    AppendLog(log, setup.Result!);
                    if (!setup.Ok)
                    {
                        log.AppendLine(SetupStep.FailureMessage(config.Commands.Setup));
                        return new CheckoutRun(false, false, TrxCounts.None, setup.Result!, null, config.Commands.Test, SetupFailed: true);
                    }
                }
            }

            log.AppendLine($"== {label} ({commit[..Math.Min(12, commit.Length)]}): {config.Commands.Build}");
            var build = await Tracked(label, "build", config.Commands.Build, () => Shell(config.Commands.Build, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, build);
            if (!build.Succeeded)
            {
                ReportHead(label, GateCheckLog.Builds, false);
                return new CheckoutRun(false, false, TrxCounts.None, build, null, config.Commands.Test);
            }

            // Changed projects the configured build does not cover are built too (ADR 0108). Only the branch run has them.
            var headPlan = fixedPlan ?? planner?.Invoke(path);
            if (fixedPlan is null && headPlan is { ExtraBuilds.Count: > 0 })
            {
                foreach (var project in headPlan.ExtraBuilds)
                {
                    var extraCommand = BuildCoverage.BuildCommandFor(config.Commands.Build, project);
                    log.AppendLine($"== {label}: {project} is not covered by the configured build, building it: {extraCommand}");
                    var extraBuild = await Tracked(label, "build", extraCommand, () => Shell(extraCommand, path, ct), Outcome).ConfigureAwait(false);
                    AppendLog(log, extraBuild);
                    if (!extraBuild.Succeeded)
                    {
                        ReportHead(label, GateCheckLog.Builds, false);
                        return new CheckoutRun(false, false, TrxCounts.None, extraBuild, null, config.Commands.Test);
                    }
                }
            }

            ReportHead(label, GateCheckLog.Builds, true);

            // A fresh results folder that only the harness knows, outside every worktree: only TRX files
            // this run wrote are counted. Console text is never used for counting.
            var results = Path.Combine(worktreeRoot, InternalName(workItemId, label + "-trx-" + Guid.NewGuid().ToString("N")[..8]));
            DeleteFolder(results);
            Directory.CreateDirectory(results);
            try
            {
                var plan = headPlan;
                if (plan is { BuildOnly: true })
                {
                    // Docs only: the build ran, no test runs. Zero tests on both sides, counted, so no count or pass finding.
                    log.AppendLine($"== {label}: {plan.Description}");
                    return new CheckoutRun(true, true, new TrxCounts(1, 0, 0, 0), build, null, config.Commands.Test, Plan: plan);
                }

                if (plan is { IsAffected: true } && !IsDotnetTest(config.Commands.Test))
                {
                    plan = Fallback(plan, "the test command is not dotnet test");
                }
                else if (plan is { IsAffected: true } && !UsesHarnessTrx())
                {
                    plan = Fallback(plan, "gate.testReport is set, so the configured report is read from a full run");
                }

                if (plan is not null)
                {
                    log.AppendLine($"== {label}: {plan.Description}");
                }

                if (plan is { IsAffected: true })
                {
                    // Only reached for dotnet test with the default report setting (checked above): the harness' TRX files are counted.
                    return await RunAffectedAsync(path, label, plan, results, build, log, ct).ConfigureAwait(false);
                }

                var testCommand = TrxTestCounts.WithTrxLogger(config.Commands.Test, results) ?? config.Commands.Test;
                log.AppendLine($"== {label}: {testCommand}");
                var started = DateTime.UtcNow.AddSeconds(-2);
                // Report files already in the checkout (committed to the repo) are not this run's result.
                var before = TestReportCounts.Snapshot(path, config.Gate.TestReport ?? new TestReportConfig());
                var test = await Tracked(label, "test", testCommand, () => Shell(testCommand, path, ct), Outcome).ConfigureAwait(false);
                AppendLog(log, test);
                if (test.TimedOut)
                {
                    // Partial result files of a stopped run are not counted, and no failed test is run again.
                    return new CheckoutRun(true, false, TrxCounts.None, build, test, testCommand, Plan: plan);
                }

                if (test.Succeeded)
                {
                    ReportHead(label, GateCheckLog.Tests, true);
                }

                var counts = ReadRunCounts(results, path, started, before, log);
                if (!test.Succeeded && UsesHarnessTrx())
                {
                    var rerun = await RetryFailedAsync(label, results, started, counts, log, InCheckout(path), ct, changedPaths: changedPaths).ConfigureAwait(false);
                    if (rerun.Passed)
                    {
                        return new CheckoutRun(true, true, counts with { Failed = 0, FailedNames = [] }, build, test, testCommand, Plan: plan, FlakyTests: rerun.Flaky);
                    }

                    if (rerun.Flaky.Count > 0)
                    {
                        // Some failed tests were flaky, the others failed in every rerun: only those stand against the branch.
                        counts = counts with { Failed = rerun.Remaining.Count, FailedNames = rerun.Remaining };
                        return new CheckoutRun(true, false, counts, build, test, testCommand, Plan: plan, FlakyTests: rerun.Flaky);
                    }
                }

                // A chained command stops at its first failing part, and an aborted run did not reach every test: the
                // failed names are then not all the failures, so they count as unknown.
                if (!test.Succeeded && (config.Commands.Test.Contains("&&", StringComparison.Ordinal) || IsAborted(test)))
                {
                    counts = counts with { FailedNames = null };
                }

                return new CheckoutRun(true, test.Succeeded, counts, build, test, testCommand, Plan: plan);
            }
            finally
            {
                DeleteFolder(results);
            }
        }
        finally
        {
            await git.RemoveWorktreeAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool IsAborted(ProcessResult test) => test.Output.Contains("Test Run Aborted", StringComparison.Ordinal);

    /// <summary>Most failed tests run again before a failure counts; more than this is not timing noise.</summary>
    public const int MaxRetriedTests = 10;

    /// <summary>
    /// Runs the tests that failed again, alone (<see cref="GateRerun"/>). With <paramref name="changedPaths"/> (the branch
    /// of the merge gate) a test in a file the change does not touch is rerun up to <see cref="GateRerun.MaxReruns"/>
    /// times and is flaky when any rerun passes; without it every failed test is rerun once. When all pass, they failed
    /// on timing (the machine runs several tasks at once), not on the change.
    /// </summary>
    private async Task<RerunOutcome> RetryFailedAsync(string label, string results, DateTime started, TrxCounts counts,
        StringBuilder log, Func<string, CancellationToken, Task<ProcessResult>> shell, CancellationToken ct, string? testCommand = null,
        IReadOnlyList<string>? changedPaths = null)
    {
        var failed = TrxTestCounts.FailedTests(results, started);
        if (failed.Count == 0 || failed.Count > MaxRetriedTests || counts.Failed != failed.Count)
        {
            return RerunOutcome.None(failed);
        }

        var retryResults = results + "-retry";
        try
        {
            var round = 0;
            return await GateRerun.RunAsync(label, failed, changedPaths, changedPaths is null ? 1 : GateRerun.MaxReruns, async tests =>
            {
                round++;
                var folder = retryResults + round.ToString(System.Globalization.CultureInfo.InvariantCulture);
                DeleteFolder(folder);
                Directory.CreateDirectory(folder);
                try
                {
                    var retry = TrxTestCounts.RetryCommand(testCommand ?? config.Commands.Test, tests);
                    var command = retry is null ? null : TrxTestCounts.WithTrxLogger(retry, folder);
                    if (command is null)
                    {
                        return null;
                    }

                    var retryStarted = DateTime.UtcNow.AddSeconds(-2);
                    var run = await shell(command, ct).ConfigureAwait(false);
                    AppendLog(log, run);
                    var again = ReadCounts(folder, retryStarted, log);
                    if (!again.Found || again.Total == 0)
                    {
                        return new RerunRound(command, new HashSet<string>());
                    }

                    // A test passed when it ran in the rerun and did not fail there.
                    var ran = TrxTestCounts.TestNames(folder, retryStarted) ?? new HashSet<string>();
                    var failedAgain = TrxTestCounts.FailedTests(folder, retryStarted);
                    return new RerunRound(command, tests.Where(t => ran.Contains(t) && !failedAgain.Contains(t)).ToHashSet(StringComparer.Ordinal));
                }
                finally
                {
                    DeleteFolder(folder);
                }
            }, log).ConfigureAwait(false);
        }
        finally
        {
            DeleteFolder(retryResults);
        }
    }

    /// <summary>
    /// Runs the configured test command in a folder an agent worked in (the checks after a slice and after a fix),
    /// with the gate's rule for tests that fail on timing (D-029): when at most <see cref="MaxRetriedTests"/> failed,
    /// they are run once more alone, and the run passes when all of them do. <paramref name="shell"/> runs a command
    /// line there; null runs it in the shell.
    /// </summary>
    public async Task<TestCommandRun> RunTestsAsync(string workItemId, string label, string path,
        Func<string, CancellationToken, Task<ProcessResult>>? shell, CancellationToken ct, string? testCommand = null)
    {
        shell ??= InCheckout(path);
        var log = new StringBuilder();
        var results = Path.Combine(worktreeRoot, InternalName(workItemId, "check-trx-" + Guid.NewGuid().ToString("N")[..8]));
        Directory.CreateDirectory(results);
        try
        {
            var plain = (testCommand ?? config.Commands.Test).Trim();
            var command = (UsesHarnessTrx(plain) ? TrxTestCounts.WithTrxLogger(plain, results) : null) ?? plain;
            log.AppendLine($"== {label}: {command}");
            var started = DateTime.UtcNow.AddSeconds(-2);
            var run = await shell(command, ct).ConfigureAwait(false);
            AppendLog(log, run);
            IReadOnlyList<string> flaky = [];
            var rerunPassed = false;
            if (!run.Succeeded && !run.TimedOut && UsesHarnessTrx(plain))
            {
                var rerun = await RetryFailedAsync(label, results, started, ReadCounts(results, started, log), log, shell, ct, plain).ConfigureAwait(false);
                flaky = rerun.Passed ? rerun.Flaky : [];
                rerunPassed = rerun.Passed;
            }

            return new TestCommandRun(run.Succeeded || rerunPassed, log.ToString(), flaky);
        }
        finally
        {
            DeleteFolder(results);
            DeleteFolder(results + "-retry");
        }
    }

    private Func<string, CancellationToken, Task<ProcessResult>> InCheckout(string path) =>
        (command, ct) => Shell(command, path, ct);

    /// <summary>
    /// The plan for the checks after a slice or a resolved conflict (ADR 0071): the gate's selection, with the same fallbacks to the
    /// full command when it is not plain <c>dotnet test</c> or <c>gate.testReport</c> is set. <paramref name="changes"/> null (no merge base)
    /// falls back to full. Scope full gives <see cref="TestPlan.Full"/>.
    /// </summary>
    public TestPlan PlanForCheck(string root, IReadOnlyList<FileChange>? changes)
    {
        if (!NarrowScope)
        {
            return TestPlan.Full;
        }

        if (changes is null)
        {
            return TestPlan.FullByFallback("the merge base of the branch could not be found");
        }

        var plan = PlanFor(root, changes);
        if (plan.BuildOnly || !plan.IsAffected)
        {
            return plan;
        }

        if (!IsDotnetTest(config.Commands.Test))
        {
            return Fallback(plan, "the test command is not dotnet test");
        }

        return UsesHarnessTrx() ? plan : Fallback(plan, "gate.testReport is set, so the configured report is read from a full run");
    }

    /// <summary>A full-run fallback that keeps what the selection found about changed projects (ADR 0108).</summary>
    private static TestPlan Fallback(TestPlan plan, string reason) =>
        TestPlan.FullByFallback(reason) with { ChangedProjects = plan.ChangedProjects, UncoveredProjects = plan.UncoveredProjects, ExtraBuilds = plan.ExtraBuilds };

    private TestPlan PlanFor(string root, IReadOnlyList<FileChange> changes)
    {
        try
        {
            var graph = ProjectGraph.Load(root);
            var plan = GateScopeSelector.Select(config.Gate.Scope, changes, graph, path => CarriesSlowTrait(root, path),
                CiScope ? project => TestSourcesOf(root, project) : null);
            return WithAlwaysRun(plan with { ExtraBuilds = BuildCoverage.Missing(config.Commands.Build, root, graph, plan.ChangedProjects) });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return TestPlan.FullByFallback($"the project files could not be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Adds the <c>gate.alwaysRunTests</c> entries to an affected plan. A project the change already picked keeps its whole run
    /// (the entry's filter does not narrow it); a new project runs with the entry's filter. Full and build-only plans are unchanged.
    /// </summary>
    private TestPlan WithAlwaysRun(TestPlan plan)
    {
        var entries = (config.Gate.AlwaysRunTests ?? []).Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Project)).ToList();
        if (entries.Count == 0 || !plan.IsAffected || plan.BuildOnly)
        {
            return plan;
        }

        var projects = plan.TestProjects.ToList();
        var filters = plan.TestFilters.ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var entry in entries)
        {
            var project = entry.Project.Trim().Replace('\\', '/');
            if (projects.Contains(project, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            projects.Add(project);
            added.Add(string.IsNullOrWhiteSpace(entry.Filter) ? project : $"{project} (filter {entry.Filter!.Trim()})");
            if (!string.IsNullOrWhiteSpace(entry.Filter))
            {
                filters[project] = entry.Filter!.Trim();
            }
        }

        return plan with
        {
            TestProjects = projects,
            TestFilters = filters,
            Description = plan.Description + (added.Count > 0 ? $"; always-run tests (gate.alwaysRunTests): {string.Join(", ", added)}" : string.Empty),
        };
    }

    /// <summary>The C# sources under the folder of a test project (bin and obj left out); empty when they cannot be read (ADR 0236).</summary>
    private static IReadOnlyList<TestSource> TestSourcesOf(string root, string project)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, project)))!;
            var result = new List<TestSource>();
            foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (relative.Split('/').Any(p => p is "bin" or "obj"))
                {
                    continue;
                }

                result.Add(new TestSource(relative, File.ReadAllText(file)));
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static readonly System.Text.RegularExpressions.Regex SlowTrait =
        new("Trait\\(\\s*\"Category\"\\s*,\\s*\"" + System.Text.RegularExpressions.Regex.Escape("E2E") + "\"", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>Whether a changed test source has the end-to-end trait of docs/TESTING.md (ADR 0165).</summary>
    private static bool CarriesSlowTrait(string root, string path)
    {
        try
        {
            var file = Path.Combine(root, path);
            return File.Exists(file) && SlowTrait.IsMatch(File.ReadAllText(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsDotnetTest(string command)
    {
        return TrxTestCounts.IsPlainDotnetTest(command);
    }

    /// <summary>The test filter an affected run adds: end-to-end classes are left to the post-merge and nightly runs (ADR 0165).</summary>
    public const string SlowTestFilter = "Category!=E2E";

    /// <summary>
    /// The configured <c>dotnet test</c> command for one test project: its solution or project argument is
    /// replaced by <paramref name="project"/> and <c>--no-build</c> is added, because the solution was built once.
    /// The filter <see cref="SlowTestFilter"/> is added too, joined with a <c>--filter</c> the command already has (ADR 0165).
    /// </summary>
    public static string AffectedTestCommand(string testCommand, string project, bool includeSlow = false, string? classFilter = null)
    {
        var tokens = System.Text.RegularExpressions.Regex.Matches(testCommand.Trim(), "\"[^\"]*\"|\\S+").Select(m => m.Value).Skip(2);
        var kept = tokens.Where(t =>
        {
            var bare = t.Trim('"');
            return t.StartsWith('-') || !(bare.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                || bare.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                || bare.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)
                || bare.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        }).ToList();
        if (!string.IsNullOrEmpty(classFilter))
        {
            // ADR 0236: the test classes that cover the change, joined with a filter the command already has.
            var existing = kept.FindIndex(t => string.Equals(t, "--filter", StringComparison.OrdinalIgnoreCase));
            if (existing >= 0 && existing + 1 < kept.Count)
            {
                kept[existing + 1] = $"\"({kept[existing + 1].Trim('"')})&({classFilter})\"";
            }
            else
            {
                kept.Add("--filter");
                kept.Add($"\"{classFilter}\"");
            }
        }

        var at = includeSlow ? -2 : kept.FindIndex(t => string.Equals(t, "--filter", StringComparison.OrdinalIgnoreCase));
        if (at == -1)
        {
            kept.Add($"--filter \"{SlowTestFilter}\"");
        }
        else if (at >= 0 && at + 1 < kept.Count && !kept[at + 1].Contains(SlowTestFilter, StringComparison.Ordinal))
        {
            kept[at + 1] = $"\"({kept[at + 1].Trim('"')})&{SlowTestFilter}\"";
        }

        return $"dotnet test \"{project}\" {string.Join(' ', kept)} --no-build".Replace("  ", " ", StringComparison.Ordinal);
    }

    private async Task<CheckoutRun> RunAffectedAsync(string path, string label, TestPlan plan, string results, ProcessResult build, StringBuilder log, CancellationToken ct)
    {
        int files = 0, total = 0, skipped = 0, failed = 0;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var namesComplete = true;
        var failedNames = new SortedSet<string>(StringComparer.Ordinal);
        var failedComplete = true;
        var details = new List<FailedTestDetail>();
        var succeeded = true;
        ProcessResult? last = null;
        var projects = new List<(string Folder, string Command)>();
        foreach (var project in plan.TestProjects)
        {
            if (!File.Exists(Path.Combine(path, project)))
            {
                log.AppendLine($"== {label}: {project} does not exist in this checkout, so it is not run here");
                continue;
            }

            var folder = Path.Combine(results, $"p{projects.Count}");
            Directory.CreateDirectory(folder);
            projects.Add((folder, TrxTestCounts.WithTrxLogger(AffectedTestCommand(config.Commands.Test, project, plan.UnfilteredTestProjects.Contains(project, StringComparer.OrdinalIgnoreCase),
                plan.TestFilters.TryGetValue(project, out var classFilter) ? classFilter : null), folder)!));
        }

        var ran = projects.Count;
        if (ran > 1)
        {
            log.AppendLine($"== {label}: the {ran} test projects run at the same time, at most {MaxParallelTestProjects} at once; their output follows in plan order");
        }

        var runs = await RunProjectsAsync(path, label, projects.Select(p => p.Command).ToList(), ct).ConfigureAwait(false);
        for (var i = 0; i < projects.Count; i++)
        {
            var (folder, command) = projects[i];
            var (test, started) = runs[i];
            log.AppendLine($"== {label}: {command}");
            if (test is null)
            {
                // Stopped because another project of this run timed out; the timed out one is reported below.
                log.AppendLine("-> stopped: another test project of this run timed out");
                continue;
            }

            AppendLog(log, test);
        }

        if (runs.FirstOrDefault(r => r.Test is { TimedOut: true }).Test is { } timedOut)
        {
            // The caller stops the gate on a timed out run: the other projects and the counts do not matter.
            return new CheckoutRun(true, false, TrxCounts.None, build, timedOut, config.Commands.Test, Plan: plan);
        }

        for (var i = 0; i < projects.Count; i++)
        {
            var folder = projects[i].Folder;
            var (test, started) = runs[i];
            last = test!;
            succeeded &= test!.Succeeded;
            var counts = ReadCounts(folder, started, log);
            TrxCounts.Collect(names, ref namesComplete, counts);
            TrxCounts.CollectFailed(failedNames, ref failedComplete, counts);
            TrxCounts.CollectDetails(details, counts);
            // A project that failed without a failed test (crash), or was aborted, has failures nobody can name.
            failedComplete &= test.Succeeded || (counts.Failed > 0 && !IsAborted(test));
            files += counts.Files;
            total += counts.Total;
            skipped += counts.Skipped;
            failed += counts.Failed;
            if (!counts.Found)
            {
                // Not counted: leave Found false so the gate fails closed.
                files = 0;
                break;
            }
        }

        // No project to run here (the base of a brand new test project): zero tests, counted.
        var found = ran == 0 || files > 0;
        var summed = ran == 0 ? new TrxCounts(1, 0, 0, 0) { Names = [] }
            : new TrxCounts(found ? files : 0, total, skipped, failed)
            {
                Names = namesComplete && found ? [.. names] : null,
                FailedNames = failedComplete && found ? [.. failedNames] : null,
                FailedDetails = details.Count > 0 ? details : null,
            };
        return new CheckoutRun(true, succeeded, summed,
            build, last, config.Commands.Test, Plan: plan);
    }

    /// <summary>
    /// How many test projects of one checkout run at once: as many as <c>dotnet test</c> of the solution runs (MSBuild's
    /// default, one per processor). Each project already writes into a results folder of its own.
    /// </summary>
    public static int MaxParallelTestProjects { get; } = Math.Max(1, Environment.ProcessorCount);

    /// <summary>
    /// Runs the test commands of one checkout at the same time (at most <see cref="MaxParallelTestProjects"/>), one result per
    /// command in the order given, with the time from which its result files count. The test projects of a solution are
    /// independent test hosts, the way <c>dotnet test</c> of the solution runs them, so the slowest project, not the sum of
    /// all, sets the time of the step. When one times out the others are stopped (their result is null): the caller stops
    /// the gate on a timeout, so their results would not be used.
    /// </summary>
    private async Task<IReadOnlyList<(ProcessResult? Test, DateTime Started)>> RunProjectsAsync(string path, string label, IReadOnlyList<string> commands, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var slots = new SemaphoreSlim(MaxParallelTestProjects);

        async Task<(ProcessResult? Test, DateTime Started)> RunOne(string command)
        {
            await slots.WaitAsync(stop.Token).ConfigureAwait(false);
            try
            {
                var started = DateTime.UtcNow.AddSeconds(-2);
                var test = await Tracked(label, "test", command, () => Shell(command, path, stop.Token), Outcome).ConfigureAwait(false);
                if (test.TimedOut)
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                }

                return (test, started);
            }
            finally
            {
                slots.Release();
            }
        }

        async Task<(ProcessResult? Test, DateTime Started)> Guarded(string command)
        {
            try
            {
                return await RunOne(command).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested)
            {
                return (null, DateTime.UtcNow);
            }
        }

        return await Task.WhenAll(commands.Select(Guarded)).ConfigureAwait(false);
    }

    /// <summary>
    /// For <c>dotnet test</c> with the default report setting the harness' TRX folder is read. Otherwise the
    /// report files the test command wrote into the checkout are read, by gate.testReport.
    /// </summary>
    private TrxCounts ReadRunCounts(string results, string checkout, DateTime started,
        IReadOnlyDictionary<string, (long Length, long Ticks)> before, StringBuilder log)
    {
        var report = config.Gate.TestReport ?? new TestReportConfig();
        return UsesHarnessTrx() ? ReadCounts(results, started, log) : ReadReportCounts(checkout, report, before, log);
    }

    /// <summary>True for <c>dotnet test</c> with the default report setting: the harness' own TRX folder is counted.</summary>
    private bool UsesHarnessTrx(string? testCommand = null)
    {
        var report = config.Gate.TestReport ?? new TestReportConfig();
        return IsDotnetTest(testCommand ?? config.Commands.Test)
            && string.IsNullOrWhiteSpace(report.Path)
            && report.Kind is TestReportKinds.Auto or TestReportKinds.Trx;
    }

    private static TrxCounts ReadReportCounts(string checkout, TestReportConfig report,
        IReadOnlyDictionary<string, (long Length, long Ticks)> before, StringBuilder log)
    {
        try
        {
            var counts = TestReportCounts.Read(checkout, report, before);
            log.AppendLine(counts.Found
                ? $"-> test report ({report.Kind}): {counts.Files} file(s), {counts.Total} tests, {counts.Skipped} skipped, {counts.Failed} failed"
                : "-> test report: no supported report file found, so the tests could not be counted and the test count is unknown (set gate.testReport to point at the report)");
            return counts;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log.AppendLine($"-> test report could not be read, so the tests could not be counted: {ex.Message}");
            return TrxCounts.None;
        }
    }

    private static TrxCounts ReadCounts(string results, DateTime started, StringBuilder log)
    {
        try
        {
            var counts = TrxTestCounts.Read(results, started);
            log.AppendLine(counts.Found
                ? $"-> TRX: {counts.Files} file(s), {counts.Total} tests, {counts.Skipped} skipped, {counts.Failed} failed"
                : "-> TRX: no result files, so the tests could not be counted");
            return counts;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log.AppendLine($"-> TRX could not be read, so the tests could not be counted: {ex.Message}");
            return TrxCounts.None;
        }
    }

    private static void DeleteFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover results folder is harmless: the next run uses a new name.
        }
    }

    /// <summary>Reports a check of the branch's checkout; the base's build and tests judge nothing of the change.</summary>
    private static void ReportHead(string label, string check, bool passed)
    {
        if (label == "gate-head")
        {
            GateProgress.Current?.Check(check, passed);
        }
    }

    /// <summary>
    /// Runs one gate command and tells the gate's <see cref="GateProgress"/> (when there is one) that it started and how it
    /// ended, so the run log and the pool status show what the gate is doing while it runs (task 919).
    /// </summary>
    private async Task<T> Tracked<T>(string label, string step, string command, Func<Task<T>> run, Func<T, string> outcome)
    {
        var progress = GateProgress.Current;
        if (progress is null)
        {
            return await run().ConfigureAwait(false);
        }

        // The branch's build and tests are the Builds and Tests pass checks of the gate: they show as running while they run (#582).
        if (label == "gate-head" && step is "build" or "test")
        {
            progress.CheckStarted(step == "build" ? GateCheckLog.Builds : GateCheckLog.Tests);
        }

        var started = progress.Started(label, step, command, CommandTimeout);
        var ended = "stopped";
        try
        {
            var result = await run().ConfigureAwait(false);
            ended = outcome(result);
            return result;
        }
        finally
        {
            progress.Ended(label, step, started, ended);
        }
    }

    private static string Outcome(ProcessResult result) => result.TimedOut ? "timed out" : $"ended with exit code {result.ExitCode}";

    private static string SetupEnd(SetupOutcome setup) => setup.Skipped ? "skipped, unchanged since the last successful run" : Outcome(setup.Result!);

    private static void AppendLog(StringBuilder log, ProcessResult result)
    {
        var output = result.Output;
        if (output.Length > MaxLogCharsPerStep)
        {
            output = "(earlier output cut)\n" + output[^MaxLogCharsPerStep..];
        }

        log.AppendLine(output);
        log.AppendLine(result.TimedOut ? "-> timed out" : $"-> exit code {result.ExitCode}");
    }


}

/// <summary>The test command of an agent's folder: its result, the whole output, and the tests that only passed when run again alone.</summary>
public sealed record TestCommandRun(bool Succeeded, string Output, IReadOnlyList<string> FlakyTests);

/// <summary>
/// Build and test of one commit on a clean checkout. <see cref="Build"/> and <see cref="Test"/> hold the
/// full output; both are null when the result came from the base cache, and Test is null when the build failed.
/// </summary>
public sealed record CheckoutRun(
    bool BuildSucceeded,
    bool TestsSucceeded,
    TrxCounts Counts,
    ProcessResult? Build,
    ProcessResult? Test,
    string TestCommand,
    bool FromCache = false,
    TestPlan? Plan = null,
    IReadOnlyList<string>? FlakyTests = null,
    bool SetupFailed = false)
{
    /// <summary>How long this run waited for another task's run of the same commit before it had a result. Zero for none.</summary>
    public TimeSpan Waited { get; init; }

    /// <summary>Where a base result came from (ADR 0236): a fresh run, the cache for the base tree, or another task's run. Null for a branch run.</summary>
    public string? BaseSource { get; init; }

    /// <summary>When that waiting began; null when there was none.</summary>
    public DateTimeOffset? WaitStarted { get; init; }

    /// <summary>The names of the tests this run counted (<see cref="TrxCounts.Names"/>); null when unknown.</summary>
    public IReadOnlyList<string>? TestNames => Counts.Names;
}
