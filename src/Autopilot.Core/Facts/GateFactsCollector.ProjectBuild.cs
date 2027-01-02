using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Gate;
using Autopilot.Core.Impact;

namespace Autopilot.Core.Facts;

// The base builds only the test projects it runs (ADR 0296, issue 995).
public sealed partial class GateFactsCollector
{
    /// <summary>Options of <c>dotnet build</c> that stand alone and mean the same for one project as for the solution.</summary>
    private static readonly HashSet<string> BuildSwitches = new(StringComparer.OrdinalIgnoreCase)
    {
        "--no-restore", "--no-incremental", "--nologo", "--force", "--disable-build-servers", "--tl:off", "--tl:on",
        "-warnaserror", "/warnaserror", "-nologo", "/nologo", "-m", "/m", "-maxcpucount", "/maxcpucount",
    };

    /// <summary>Options that take the next argument as their value when they are not written as <c>name=value</c> or <c>name:value</c>.</summary>
    private static readonly HashSet<string> BuildValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "-c", "--configuration", "-f", "--framework", "-v", "--verbosity", "-p", "--property",
    };

    /// <summary>
    /// True for one plain <c>dotnet build</c> with at most one target, which is a solution file, and otherwise only options known to
    /// mean the same for a single project. Any other argument (a folder, another kind of file, single quotes, an unknown option) is
    /// false: the configured build then runs, so a doubt costs time and never changes what is judged.
    /// </summary>
    public static bool IsPlainSolutionBuild(string? buildCommand)
    {
        if (string.IsNullOrWhiteSpace(buildCommand))
        {
            return false;
        }

        var command = buildCommand.Trim();
        if (command.IndexOfAny([';', '|', '&', '<', '>', '`', '$', '%', '\'', '\n', '\r']) >= 0)
        {
            return false;
        }

        // Quotes only around a whole argument.
        var tokens = Regex.Matches(command, "\"[^\"]*\"(?!\\S)|\\S+", RegexOptions.None, TimeSpan.FromSeconds(1)).Select(m => m.Value).ToList();
        if (tokens.Count < 2
            || !string.Equals(tokens[0], "dotnet", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(tokens[1], "build", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var targets = 0;
        for (var i = 2; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (BuildValueOptions.Contains(token))
            {
                if (++i == tokens.Count || tokens[i].StartsWith('-'))
                {
                    return false;
                }
            }
            else if (!BuildSwitches.Contains(token) && !AttachedBuildOption().IsMatch(token))
            {
                var bare = token.Length > 1 && token[0] == '"' && token[^1] == '"' ? token[1..^1] : token;
                if (token.StartsWith('-') || bare.Contains('"') || ++targets > 1
                    || !(bare.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || bare.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                        || bare.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    // An option with its value in the same argument, such as -c:Release, --configuration=Release or /p:Name=Value.
    [GeneratedRegex(@"^(?:(?:-c|--configuration|-f|--framework|-v|--verbosity)[:=]|/v:|(?:-p|/p|--property|-property|/property):|-m:|/m:|-maxcpucount:|/maxcpucount:|-nr:|/nr:|-warnaserror:|/warnaserror:)[^""]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttachedBuildOption();

    /// <summary>Set by a checkout run that did build single projects.</summary>
    private sealed class ProjectOnlyAttempt
    {
        public bool Used { get; set; }
    }

    /// <summary>
    /// Builds and tests one commit in a fresh detached worktree of its own, the way the gate does: the
    /// configured build command, then the test command with a TRX logger into a folder only this run
    /// writes. <paramref name="name"/> and <paramref name="label"/> name the worktree. Doctor uses it too.
    /// With <c>gate.baseBuildsOnlyTestProjects</c> the base with an affected plan is first built and tested project by project;
    /// that result is kept only when it is wholly good, and otherwise the whole run is made again the configured way, in a new worktree (ADR 0296).
    /// </summary>
    public async Task<CheckoutRun> BuildAndTestCommitAsync(string name, string label, string commit, StringBuilder log, CancellationToken ct,
        Func<string, TestPlan>? planner = null, TestPlan? fixedPlan = null, IReadOnlyList<string>? changedPaths = null,
        IReadOnlyList<string>? baseFailed = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        var attempt = label == "gate-base" ? new ProjectOnlyAttempt() : null;
        // A base run of the gate keeps its worktree for gate-basetests when it built as configured (ADR 0329).
        var keep = label == "gate-base" ? new BaseKeep() : null;
        var run = await CheckoutCommitAsync(name, label, commit, log, ct, planner, fixedPlan, changedPaths, baseFailed, attempt, keep).ConfigureAwait(false);

        // A failed setup has nothing to do with what is built.
        if (attempt is not { Used: true } || run.SetupFailed || IsWhollyGood(run))
        {
            return await RepeatedAsync(run, already: false).ConfigureAwait(false);
        }

        log.AppendLine($"== {label}: the run that built only the test projects was not wholly good, so it does not count: the base is built and tested again as configured");
        if (run.Environment is { } first)
        {
            NoteRepeat(label, first, log);
        }

        var repeated = run.Environment is not null;
        run = await CheckoutCommitAsync(name, label, commit, log, ct, planner, fixedPlan, changedPaths, baseFailed, null, keep).ConfigureAwait(false);
        return await RepeatedAsync(run, repeated).ConfigureAwait(false);

        // ADR 0346: only the base is repeated, and only once. The project-only run that the configured run followed was the first try.
        async Task<CheckoutRun> RepeatedAsync(CheckoutRun made, bool already)
        {
            if (label == "gate-base" && !already && made.Environment is { } cause)
            {
                NoteRepeat(label, cause, log);
                keep = new BaseKeep();
                made = await CheckoutCommitAsync(name, label, commit, log, ct, planner, fixedPlan, changedPaths, baseFailed, null, keep).ConfigureAwait(false);
            }

            await HoldKeptBaseAsync(name, keep).ConfigureAwait(false);
            return made;
        }
    }

    private async Task HoldKeptBaseAsync(string workItemId, BaseKeep? keep)
    {
        if (keep?.Path is null)
        {
            return;
        }

        await DiscardKeptBaseAsync(workItemId, null).ConfigureAwait(false);
        keptBases[workItemId] = keep;
    }

    /// <summary>Every build and test passed, the tests were counted, none failed, and every test project ran at least one.</summary>
    private static bool IsWhollyGood(CheckoutRun run) =>
        run is { BuildSucceeded: true, TestsSucceeded: true, EveryProjectRanTests: true, Test.TimedOut: false, Counts: { Found: true, Failed: 0 } };

    /// <summary>
    /// Whether the base may build single test projects: the project switched it on, the build is a plain solution build and the tests
    /// are plain <c>dotnet test</c>. The setting is the gate's own config, never a file of the checkout it judges.
    /// </summary>
    private bool ProjectOnlyBaseBuilds => config.Gate.BaseBuildsOnlyTestProjects && IsPlainSolutionBuild(config.Commands.Build) && IsDotnetTest(config.Commands.Test) && UsesHarnessTrx();

    /// <summary>
    /// The test projects of an affected plan that exist in the checkout at <paramref name="path"/>, or null when the whole configured
    /// build runs instead: not a plan with test projects, a build or test command of another kind, no listed project exists, or one
    /// is not covered by the configured build (building it would test what the configured build leaves unbuilt).
    /// </summary>
    private IReadOnlyList<string>? BaseBuildProjects(string path, TestPlan? plan)
    {
        if (plan is not { IsAffected: true, BuildOnly: false } || plan.TestProjects.Count == 0 || !ProjectOnlyBaseBuilds)
        {
            return null;
        }

        var existing = plan.TestProjects.Where(p => File.Exists(Path.Combine(path, p))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (existing.Count == 0)
        {
            return null;
        }

        try
        {
            return BuildCoverage.Missing(config.Commands.Build, path, ProjectGraph.Load(path), existing).Count == 0 ? existing : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the projects one after the other (never at the same time: they share the <c>obj</c> folders of what they reference).
    /// Stops at the first failure and returns it; returns the last build when all succeed.
    /// </summary>
    private async Task<Autopilot.Core.Process.ProcessResult> BuildProjectsAsync(string label, IReadOnlyList<string> projects, string path, StringBuilder log, CancellationToken ct)
    {
        Autopilot.Core.Process.ProcessResult? last = null;
        foreach (var project in projects)
        {
            var command = BuildCoverage.BuildCommandFor(config.Commands.Build, project);
            log.AppendLine($"== {label}: {command}");
            last = await Tracked(label, "build", command, () => Shell(command, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, last);
            if (!last.Succeeded)
            {
                break;
            }
        }

        return last!;
    }
}
