using System.Text.RegularExpressions;
using Autopilot.Core;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Models;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// What Analyze returns: the draft with every detected value filled in, and the evidence behind each value.
/// Detected context documents are not in the draft; the form shows them as checkboxes, off by default, next to
/// <paramref name="ContextWarning"/>.
/// </summary>
public sealed record AnalyzeResult(ProjectDraft Draft, ProjectAnalysis Analysis, string ContextWarning = AnalyzeResult.RepositoryInstructionsWarning, NamingView? Naming = null)
{
    /// <summary>Shown next to the context checkboxes: a ticked file reaches every agent run.</summary>
    public const string RepositoryInstructionsWarning = "Every agent run will receive the text of the files you tick here. " + RepoAssets.PromptInjectionWarning;
}

/// <summary>What Core detected about a folder. Findings carry their examples as evidence; they are null when there is no history.</summary>
public sealed record ProposalResult(
    string Folder,
    bool HasHistory,
    string? Note,
    ConventionFinding? BranchPattern,
    ConventionFinding? CommitPattern,
    ConventionFinding? PullRequestTitlePattern,
    ConventionFinding? TaskIdPattern,
    Detected? Build,
    Detected? Test);

/// <summary>One detected repository asset as the page shows it.</summary>
public sealed record RepoAssetFile(string RelativePath, long SizeBytes);

/// <summary>
/// One group of detected assets. <see cref="Switch"/> is the switch that turns the group on (rules, skills) and
/// <see cref="Locked"/> is true for the MCP config and settings group, which can never be turned on.
/// </summary>
public sealed record RepoAssetGroupView(string Group, string Title, string Switch, bool Locked, IReadOnlyList<RepoAssetFile> Files);

/// <summary>What the repository-assets block shows: the warning, the allowed values and every group with its files.</summary>
public sealed record RepoAssetsView(string Warning, IReadOnlyList<string> Values, IReadOnlyList<RepoAssetGroupView> Groups)
{
    public bool IsEmpty => Groups.All(g => g.Files.Count == 0);
}

/// <summary>The model one agent role uses and where it comes from: task, pool, project or default.</summary>
public sealed record EffectiveModel(string Role, string Model, string Source, IReadOnlyList<string> Problems);

/// <summary>The result of the checks of one wizard step.</summary>
public sealed record StepCheckResult(int Step, bool Passed, IReadOnlyList<CheckLine> Checks, bool Reused = false);

/// <summary>
/// The logic behind the add-project wizard and the settings page: defaults for a folder, the draft, the
/// checks of each step (the same code as <c>autopilot doctor</c>), and saving. Endpoints only call this.
/// </summary>
public sealed partial class SetupService(WebUiOptions options)
{
    public const int LastStep = 6;
    public const int PreviewPageSize = 10;

    private static readonly IReadOnlyDictionary<int, string[]> StepChecks = new Dictionary<int, string[]>
    {
        [1] = ["folder", "git repository", "base branch"],
        [2] = ["build command", "test command"],
        [3] = ["writable paths", "test files", "context"],
        [4] = ["task source", "environment", "work items", "publisher", "local tasks", "azure devops"],
        [5] = ["identity", "config", "agent commands", "dotnet", "node", "npm", "pnpm", "yarn", "python", "go", "cargo", "mvn", "gradle", "git", "claude"],
    };

    /// <summary>A draft with the values found for a folder (build and test commands, paths, base branch).</summary>
    public async Task<ProjectDraft> DefaultsAsync(string folder, string? baseBranch, CancellationToken ct)
    {
        var path = FullFolder(folder);
        var config = await options.Checker.DetectDefaultsAsync(path, baseBranch, ct).ConfigureAwait(false);
        if (config.WritablePaths.Count == 0)
        {
            config = config with { WritablePaths = new AutopilotConfig().WritablePaths };
        }

        var key = SuggestKey(path);
        return ProjectDraft.FromConfig(config, key, key, path, ProjectRegistry.LocalSource);
    }

    /// <summary>
    /// Analyzes a folder (read-only, no model, no network) and returns a complete draft plus the evidence. When the
    /// folder is inside a repository the whole repository is used, so the draft always names the repository's top folder.
    /// </summary>
    public async Task<AnalyzeResult> AnalyzeAsync(string folder, CancellationToken ct)
    {
        var detection = await ProjectProposal.DetectAsync(FullFolder(folder), ct).ConfigureAwait(false);
        var analysis = detection.Analysis;
        // The naming templates the history proposes are part of the draft; the review page shows them with their evidence.
        var config = ProjectProposal.WithConventions(AnalysisApplier.ToConfig(analysis), detection.Conventions);
        // No stack recognised: build and test stay empty (the page shows an example), not the .NET default.
        if (analysis.Build is null || analysis.Test is null)
        {
            config = config with { Commands = config.Commands with { Build = analysis.Build is null ? string.Empty : config.Commands.Build, Test = analysis.Test is null ? string.Empty : config.Commands.Test } };
        }

        var draft = ProjectDraft.FromConfig(config, analysis.Key.Value, analysis.DisplayName.Value, analysis.Folder, analysis.TaskSource.Value);
        analysis = await PythonMachineAsync(analysis, ct).ConfigureAwait(false);
        var naming = NamingViews.Build(detection.Conventions, draft.BranchTemplate, draft.CommitTemplate, draft.PrTitleTemplate);
        return new AnalyzeResult(draft, analysis, Naming: naming);
    }

    /// <summary>
    /// For a Python project, asks the machine which interpreter (and whether uv) the commands would find, and adds the mismatch
    /// warning before any check runs. Other projects are returned as they are.
    /// </summary>
    private static async Task<ProjectAnalysis> PythonMachineAsync(ProjectAnalysis analysis, CancellationToken ct)
    {
        if (!analysis.Stacks.Any(s => s.Kind == "python"))
        {
            return analysis;
        }

        async Task<string?> Version(string command)
        {
            try
            {
                var result = await ShellRunner.RunAsync(command, analysis.Folder, TimeSpan.FromSeconds(10), null, ct).ConfigureAwait(false);
                var line = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                return result.Succeeded && line is not null && char.IsAsciiLetter(line[0]) ? line : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }

        return PythonHints.Enrich(analysis, await Version("python --version").ConfigureAwait(false), await Version("uv --version").ConfigureAwait(false) is not null);
    }

    /// <summary>The live examples and problems of three templates, built from the sample task. Needs no folder.</summary>
    public static NamingPreview NamingPreviewOf(NamingBody body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return NamingViews.Preview(body.BranchTemplate, body.CommitTemplate, body.PrTitleTemplate);
    }

    /// <summary>
    /// The naming check of a project's settings: validates the draft's templates, builds the sample result and compares
    /// the commit and pull request title templates with the repository history (a warning only).
    /// </summary>
    public async Task<NamingCheck> NamingCheckAsync(ProjectScope scope, ProjectDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var config = draft.ApplyTo(ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder));
        ConventionProposal? conventions = null;
        try
        {
            var input = await ConventionGitReader.ReadAsync(scope.Project.RepositoryFolder, null, ct).ConfigureAwait(false);
            conventions = ConventionDetector.Detect(input);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A folder git cannot read has no history to compare with.
        }

        return NamingViews.Check(config, conventions);
    }

    /// <summary>The detected conventions of a folder, as Core reports them. Only maps; no detection happens here.</summary>
    public async Task<ProposalResult> ProposalAsync(string folder, CancellationToken ct)
    {
        var detection = await ProjectProposal.DetectAsync(FullFolder(folder), ct).ConfigureAwait(false);
        var c = detection.Conventions;
        var hasHistory = c is { HasHistory: true };
        var note = hasHistory ? null : c?.Note ?? "There is no git history to read conventions from.";
        return new ProposalResult(
            detection.Analysis.Folder,
            hasHistory,
            note,
            hasHistory ? c!.BranchPattern : null,
            hasHistory ? c!.CommitPattern : null,
            hasHistory ? c!.PullRequestTitlePattern : null,
            hasHistory ? c!.TaskIdPattern : null,
            detection.Analysis.Build,
            detection.Analysis.Test);
    }

    /// <summary>The draft of a registered project, read from its settings file.</summary>
    public ProjectDraft Load(ProjectScope scope)
    {
        var view = scope.Settings.Read();
        return ProjectDraft.FromConfig(view.Config, scope.Project.Key, scope.Project.DisplayName, scope.Project.RepositoryFolder, scope.Project.TaskSource);
    }

    /// <summary>One style fact of the repository for the wizard step "Style facts": what was found, how many files follow it, examples.</summary>
    public sealed record StyleFactView(string Name, string Value, double Share, IReadOnlyList<string> ExamplePaths);

    /// <summary>The style facts of a folder (read only). Facts that could not be determined are only counted.</summary>
    public static object StyleFactsOf(string folder)
    {
        var path = SafeFolder(folder) ?? throw new ArgumentException($"There is no folder \"{folder}\".");
        var all = StyleFactsReader.ReadAll(path);
        return new
        {
            facts = all.Where(f => !f.IsUnknown).Select(f => new StyleFactView(f.Name, f.Value, f.Share, f.ExamplePaths)).ToArray(),
            unknown = all.Count(f => f.IsUnknown),
        };
    }

    /// <summary>The repository's own agent assets in a folder (read only), grouped, with the prompt injection warning.</summary>
    public static RepoAssetsView RepoAssetsOf(string folder)
    {
        var path = SafeFolder(folder) ?? throw new ArgumentException($"There is no folder \"{folder}\".");
        var found = RepoAssetDetector.Detect(path);
        RepoAssetGroupView Group(RepoAssetGroup group, string title, string toggle, bool locked) =>
            new(group.ToString(), title, toggle, locked,
                [.. found.Where(a => a.Group == group).Select(a => new RepoAssetFile(a.RelativePath, a.SizeBytes))]);
        return new RepoAssetsView(RepoAssets.PromptInjectionWarning, RepoAssets.All,
        [
            Group(RepoAssetGroup.RulesAndInstructions, "Rules and instructions", "rules", locked: false),
            Group(RepoAssetGroup.SkillsAndCommands, "Skills and commands", "skills", locked: false),
            Group(RepoAssetGroup.McpConfigAndSettings, "MCP config and settings", "mcp", locked: true),
        ]);
    }

    /// <summary>
    /// The model each agent role will use with the draft's settings, and where it comes from (task, pool, project or
    /// default), as <see cref="ModelResolver"/> picks it. Problems name a model that is unknown and was skipped.
    /// </summary>
    public IReadOnlyList<EffectiveModel> EffectiveModels(ProjectDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var config = draft.ApplyTo(TryLoadExisting(draft.Key) ?? new AutopilotConfig());
        return [.. new[] { ModelRole.Triage, ModelRole.Implementer, ModelRole.Reviewer }
            .Select(role => ModelResolver.Resolve(config, role))
            .Select(r => new EffectiveModel(r.Role.ToString().ToLowerInvariant(), r.Model, ModelResolver.SourceName(r.ModelSource), r.Problems))];
    }

    /// <summary>
    /// Runs the checks of one step (1 to 5) or all of them (6). Steps 2 and 6 reuse the last passed build and test result
    /// when nothing it depends on changed; <paramref name="force"/> (the person's "Run the checks again") always runs them.
    /// </summary>
    public Task<StepCheckResult> CheckAsync(int step, ProjectDraft draft, CancellationToken ct, bool force = false) =>
        CheckCoreAsync(step, draft, withHistory: true, force, ct);

    private readonly object _passedLock = new();
    private readonly Dictionary<PassedKey, PassedBuild> _passed = [];

    /// <summary>What a passed build and test result depends on. Only the server builds this; the browser sends none of it as a result.</summary>
    private sealed record PassedKey(string Build, string Test, string Folder, string BaseBranch, string BaseCommit);

    private sealed record PassedBuild(CheckLine Build, CheckLine Test, DateTimeOffset At);

    private async Task<PassedKey?> PassedKeyAsync(ProjectDraft draft, string folder, CancellationToken ct)
    {
        var branch = draft.BaseBranch.Trim();
        string? commit;
        try
        {
            commit = options.BaseCommit is { } resolve
                ? await resolve(folder, branch, ct).ConfigureAwait(false)
                : (await new GitClient(folder).ResolveBranchAsync(branch, ct).ConfigureAwait(false))?.Commit;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            commit = null;
        }

        // Without a commit there is nothing to tell a new state from the old one, so nothing is reused.
        return string.IsNullOrWhiteSpace(commit) ? null : new PassedKey(draft.BuildCommand.Trim(), draft.TestCommand.Trim(), folder, branch, commit);
    }

    private async Task<StepCheckResult> CheckCoreAsync(int step, ProjectDraft draft, bool withHistory, bool force, CancellationToken ct)
    {
        if (step is < 1 or > LastStep)
        {
            throw new ArgumentException($"There is no step {step}.");
        }

        var lines = new List<CheckLine>();
        var reused = false;
        var early = Early(step, draft);
        lines.AddRange(early);
        var folder = SafeFolder(draft.RepositoryFolder);
        if (folder is not null && !early.Any(l => l.Status == CheckLine.Fail && l.Name == "folder"))
        {
            var useSource = step is 4 or LastStep;
            var checkDraft = useSource ? draft : draft with { TaskSource = ProjectRegistry.LocalSource };
            var withBuild = step is 2 or LastStep;
            var key = withBuild ? await PassedKeyAsync(draft, folder, ct).ConfigureAwait(false) : null;
            PassedBuild? hit = null;
            if (key is not null && !force)
            {
                lock (_passedLock)
                {
                    _passed.TryGetValue(key, out hit);
                }
            }

            // Steps 1 and 2 check only their own fields: empty writable paths (step 3) must not make the settings invalid for them.
            if (step is 1 or 2 && checkDraft.WritablePaths.All(string.IsNullOrWhiteSpace))
            {
                checkDraft = checkDraft with { WritablePaths = [.. new AutopilotConfig().WritablePaths] };
            }

            // Empty build and test commands (an unknown stack) are step 2's business, and the build does not run in the other steps.
            if (step is not 2 and not LastStep)
            {
                checkDraft = checkDraft with
                {
                    BuildCommand = string.IsNullOrWhiteSpace(checkDraft.BuildCommand) ? new AutopilotConfig().Commands.Build : checkDraft.BuildCommand,
                    TestCommand = string.IsNullOrWhiteSpace(checkDraft.TestCommand) ? new AutopilotConfig().Commands.Test : checkDraft.TestCommand,
                };
            }

            if (withBuild && await PythonVersionLineAsync(folder, ct).ConfigureAwait(false) is { } pythonLine)
            {
                lines.Add(pythonLine);
            }

            if (withBuild && await UvLineAsync(draft, folder, ct).ConfigureAwait(false) is { } uvLine)
            {
                lines.Add(uvLine);
            }

            var all = await RunDoctorAsync(checkDraft, folder, skipBuild: !withBuild || hit is not null, ct).ConfigureAwait(false);
            if (hit is not null && !all.Any(l => l.Name == "config" && l.Status == CheckLine.Fail))
            {
                var note = $" (reused: it passed at {hit.At.ToLocalTime():HH:mm:ss} for the same commands, folder, base branch and base commit; press \"Run the checks again\" to run it for real)";
                all = [.. all.Select(l => l.Name switch
                {
                    "build command" => hit.Build with { Detail = hit.Build.Detail + note },
                    "test command" => hit.Test with { Detail = hit.Test.Detail + note },
                    _ => l,
                })];
                reused = true;
            }
            else if (key is not null && withBuild)
            {
                // Only a real run that passed is kept; a failed, skipped or missing result is never reused.
                var build = all.FirstOrDefault(l => l.Name == "build command");
                var test = all.FirstOrDefault(l => l.Name == "test command");
                if (build?.Status is CheckLine.Ok or CheckLine.Warn && test?.Status is CheckLine.Ok or CheckLine.Warn)
                {
                    lock (_passedLock)
                    {
                        _passed[key] = new PassedBuild(build, test, DateTimeOffset.UtcNow);
                    }
                }
                else
                {
                    lock (_passedLock)
                    {
                        _passed.Remove(key);
                    }
                }
            }

            // No naming warning below the history threshold the gate limits use: with so few merges there is nothing to match.
            if (step == LastStep && all.Any(l => l.Name == "naming" && l.Status == CheckLine.Warn))
            {
                var merged = await HistoryChangesAsync(draft, folder, ct).ConfigureAwait(false);
                if (merged.Count < GateHistory.MinimumChanges)
                {
                    all = [.. all.Select(l => l.Name == "naming" && l.Status == CheckLine.Warn
                        ? l with { Status = CheckLine.Ok, Fix = null, Detail = l.Detail.Split("; defaults, not checked", 2)[0] + $"; defaults used, only {merged.Count} merged change{(merged.Count == 1 ? "" : "s")}, no history to match yet" }
                        : l)];
                }
            }

            // In the steps that run the build, a broken config is shown too: the build and test checks are skipped while it is broken.
            lines.AddRange(step == LastStep ? all : all.Where(l => Belongs(step, l.Name) || (step == 2 && l.Name == "config" && l.Status == CheckLine.Fail)));
            if (withHistory && step is 5 or LastStep)
            {
                lines.AddRange(await GateHistoryLinesAsync(draft, folder, ct).ConfigureAwait(false));
            }
        }

        // A check that was skipped did not prove anything, so it does not count as passed.
        var passed = lines.All(l => l.Status != CheckLine.Fail)
            && Required(step).All(name => lines.Any(l => l.Name == name && l.Status is CheckLine.Ok or CheckLine.Warn));
        return new StepCheckResult(step, passed, lines, reused);
    }

    /// <summary>
    /// A warning when requires-python, .python-version or uv.lock does not fit the interpreter found. It comes before the
    /// build and test check, which takes long and would only fail with an unrelated error. Null when nothing conflicts.
    /// </summary>
    private async Task<CheckLine?> PythonVersionLineAsync(string folder, CancellationToken ct)
    {
        var requirements = PythonVersionCheck.Requirements(folder);
        if (requirements.Count == 0)
        {
            return null;
        }

        string? found;
        try
        {
            found = options.PythonVersion is { } probe
                ? await probe(folder, ct).ConfigureAwait(false)
                : (await Autopilot.Core.Process.ShellRunner.RunAsync("python --version", folder, TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false)) is { Succeeded: true } r ? r.Output : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            found = null;
        }

        return PythonVersionCheck.Warning(requirements, found) is { } warning
            ? new CheckLine(CheckLine.Warn, "python version", warning,
                "Install the Python version the project asks for and make the build and test commands use it (for example through a virtual environment made with it), or check the files above if the requirement is wrong.")
            : null;
    }

    /// <summary>
    /// When a command uses uv, or uv.lock exists, says whether uv is installed. A warning when it is missing: the
    /// proposed "uv run pytest" cannot run without it. Null when uv is not needed or is installed.
    /// </summary>
    private async Task<CheckLine?> UvLineAsync(ProjectDraft draft, string folder, CancellationToken ct)
    {
        static bool UsesUv(string command) => command.TrimStart().StartsWith("uv ", StringComparison.OrdinalIgnoreCase) || command.Contains("&& uv ", StringComparison.OrdinalIgnoreCase);
        var uses = UsesUv(draft.BuildCommand ?? string.Empty) || UsesUv(draft.TestCommand ?? string.Empty);
        if (!uses && !File.Exists(Path.Combine(folder, "uv.lock")))
        {
            return null;
        }

        string? found;
        try
        {
            found = options.UvVersion is { } probe
                ? await probe(folder, ct).ConfigureAwait(false)
                : (await Autopilot.Core.Process.ShellRunner.RunAsync("uv --version", folder, TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false)) is { Succeeded: true } r ? r.Output : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            found = null;
        }

        return string.IsNullOrWhiteSpace(found)
            ? new CheckLine(CheckLine.Warn, "uv", uses
                ? "uv is not installed on this computer, but a command uses it, so the build and test check will fail."
                : "uv.lock exists, so \"uv run pytest\" is the proposed test command, but uv is not installed on this computer.",
                "Install uv (https://docs.astral.sh/uv/getting-started/installation/) and run the checks again, or use a test command that does not need it (for example a virtual environment and python -m pytest).")
            : null;
    }

    /// <summary>Shows items from Azure DevOps for the draft's settings, so a person sees the query finds the right work.</summary>
    public async Task<WorkItemPreviewPage> PreviewAsync(ProjectDraft draft, int skip, CancellationToken ct)
    {
        if (options.AzureDevOps is null)
        {
            throw new ConflictException("Azure DevOps is not available in this build.");
        }

        var secrets = SecretProblems(draft);
        if (secrets.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", secrets));
        }

        var folder = SafeFolder(draft.RepositoryFolder) ?? throw new ArgumentException("Choose the repository folder first (step 1).");
        var config = draft with { TaskSource = ProjectRegistry.AzureDevOpsSource };
        var module = config.ApplyTo(new AutopilotConfig()).Modules.WorkItems;
        return await options.AzureDevOps.PreviewAsync(module, folder, Math.Max(0, skip), PreviewPageSize, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Imports the work items of the project's Azure DevOps query as local tasks (read only on the Azure DevOps side).
    /// A dry run only counts. Uses the saved settings of the project.
    /// </summary>
    public async Task<TrackerImportReport> ImportAsync(ProjectScope scope, bool dryRun, int? limit, CancellationToken ct)
    {
        if (options.AzureDevOps is null)
        {
            throw new ConflictException("Azure DevOps is not available in this build.");
        }

        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        var module = new[] { config.Modules.Publisher, config.Modules.WorkItems }.FirstOrDefault(m => m.Type is not null && (m.Type.Equals(ProjectRegistry.AzureDevOpsSource, StringComparison.OrdinalIgnoreCase) || m.Type.Equals("azuredevops", StringComparison.OrdinalIgnoreCase) || m.Type.Equals("ado", StringComparison.OrdinalIgnoreCase)))
            ?? throw new ArgumentException("This project is not connected to Azure DevOps yet. Open Settings, press \"Connect Azure DevOps\", fill in the steps and save.");
        var tasks = new LocalTaskService(scope.Workspace, scope.Project.Key);
        var report = await options.AzureDevOps.ImportAsync(module, scope.Project.RepositoryFolder, tasks, limit, dryRun, ct).ConfigureAwait(false);
        options.ListCache.Invalidate(scope.Project.Key);
        return report;
    }

    /// <summary>Registers the project and writes its settings. Fails with every problem named when a check fails.</summary>
    public async Task<ProjectDraft> CreateAsync(ProjectDraft draft, CancellationToken ct)
    {
        var folder = FullFolder(draft.RepositoryFolder);
        var withoutBuild = draft.AddWithoutBuild;
        if (withoutBuild)
        {
            // Task 644: the commands and paths that are still empty get placeholders that fail loudly, so the gate never passes by accident.
            draft = draft with
            {
                BuildCommand = string.IsNullOrWhiteSpace(draft.BuildCommand) ? NotSetUpCommand : draft.BuildCommand,
                TestCommand = string.IsNullOrWhiteSpace(draft.TestCommand) ? NotSetUpCommand : draft.TestCommand,
                WritablePaths = draft.WritablePaths.All(string.IsNullOrWhiteSpace) ? [.. new AutopilotConfig().WritablePaths] : draft.WritablePaths,
            };
        }

        var registry = new ProjectRegistry(options.Workspace);
        var problems = new List<string>(SecretProblems(draft));
        var config = draft.ApplyTo(new AutopilotConfig());
        problems.AddRange(ModelProblems(config));
        problems.AddRange(ConfigLoader.Validate(config));
        problems.AddRange(LegalBranchProblems(config));
        problems.AddRange(registry.Validate(new NewProject(draft.Key, folder, NameOf(draft), draft.BaseBranch.Trim(), draft.TaskSource)));
        if (problems.Count > 0)
        {
            throw new SetupRefusedException(problems);
        }

        // Cheap checks again on the server: a client cannot skip them. The build and tests run only when no passed result
        // exists for these values and this base commit; the server decides, a result from the browser is not looked at.
        foreach (var step in withoutBuild ? new[] { 5 } : [5, 2])
        {
            var result = await CheckCoreAsync(step, draft with { RepositoryFolder = folder }, withHistory: false, force: false, ct).ConfigureAwait(false);
            if (!result.Passed)
            {
                throw new SetupRefusedException([.. result.Checks.Where(c => c.Status == CheckLine.Fail).Select(c => $"{c.Name}: {c.Detail}")]);
            }
        }

        var record = registry.Add(new NewProject(draft.Key, folder, NameOf(draft), draft.BaseBranch.Trim(), draft.TaskSource));
        ConfigLoader.Save(config, record.RepositoryFolder, options.Workspace.ProjectFolder(record.Key));
        if (withoutBuild)
        {
            record = await AddSetupWarningAsync(registry, record, ct).ConfigureAwait(false);
        }

        return Load(new ProjectScope(options, record));
    }

    /// <summary>The command a project added without a passing build and test starts with until its setup task has set up the real one.</summary>
    public const string NotSetUpCommand = "echo Build and test are not set up yet: merge the task Set up build and test, or turn the setup warning off. 1>&2 && exit 1";

    /// <summary>Creates the first local task once and records the warning that names it (task 644).</summary>
    private async Task<ProjectRecord> AddSetupWarningAsync(ProjectRegistry registry, ProjectRecord record, CancellationToken ct)
    {
        var tasks = new LocalTaskService(options.Workspace, record.Key);
        var number = tasks.List(includeClosed: true).FirstOrDefault(t => t.Title == SetupWarning.TaskTitle)?.Number;
        if (number is null)
        {
            var stack = await StackTextAsync(record.RepositoryFolder, ct).ConfigureAwait(false);
            number = tasks.Add(SetupWarning.TaskTitle, SetupTaskBody(record.BaseBranch, stack), ["onboarding"], "autopilot").Number;
        }

        return registry.Update(record.Key, new ProjectUpdate(SettingsJson: SetupWarning.SettingsJson(number.Value)));
    }

    private static async Task<string> StackTextAsync(string folder, CancellationToken ct)
    {
        try
        {
            var analysis = (await ProjectProposal.DetectAsync(folder, ct).ConfigureAwait(false)).Analysis;
            return analysis.Stacks.Count == 0
                ? "No stack was detected (the repository may be empty)."
                : "Detected stack: " + string.Join(", ", analysis.Stacks.Select(s => s.Kind + (!string.IsNullOrEmpty(s.Path) && s.Path != "." ? $" ({s.Path})" : string.Empty))) + ".";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "The stack could not be detected.";
        }
    }

    public static string SetupTaskBody(string baseBranch, string stack) =>
        $"The project was added without a passing build and test. {stack}{Environment.NewLine}{Environment.NewLine}"
        + $"Do: set up the build and the tests of this repository on the base branch ({baseBranch}) so that both pass, and put the commands in the project settings (Build and test). Add the smallest working project and one test if the repository has none. Until this task is merged, or the setup warning is turned off on the Pool page, the pool starts no other task of this project.";

    /// <summary>Saves a project's settings and its registry entry from the draft. Nothing is written when it is not valid.</summary>
    public ProjectDraft Save(ProjectScope scope, ProjectDraft draft)
    {
        var problems = new List<string>(SecretProblems(draft));
        var current = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        problems.AddRange(GateLimitProblems(draft, current.Gate));
        var config = draft.ApplyTo(current);
        problems.AddRange(ModelProblems(config));
        problems.AddRange(ConfigLoader.Validate(config));
        problems.AddRange(LegalBranchProblems(config));
        if (draft.TaskSource is not (ProjectRegistry.LocalSource or ProjectRegistry.AzureDevOpsSource))
        {
            problems.Add($"The task source must be \"{ProjectRegistry.LocalSource}\" or \"{ProjectRegistry.AzureDevOpsSource}\".");
        }

        if (problems.Count > 0)
        {
            throw new SetupRefusedException(problems);
        }

        var changes = GateLimitChanges(current.Gate, config.Gate);

        new ProjectRegistry(options.Workspace).Update(scope.Project.Key, new ProjectUpdate(
            DisplayName: NameOf(draft), BaseBranch: config.BaseBranch, TaskSource: draft.TaskSource));
        ConfigLoader.Save(config, scope.Project.RepositoryFolder, scope.DataFolder);
        var history = new SettingsChangeStore(options.Workspace, scope.Project.Key);
        var now = DateTimeOffset.UtcNow;
        foreach (var (field, oldValue, newValue) in changes)
        {
            history.Append(field, oldValue.ToString(System.Globalization.CultureInfo.InvariantCulture), newValue.ToString(System.Globalization.CultureInfo.InvariantCulture), now);
        }

        options.ListCache.Invalidate(scope.Project.Key);
        return Load(new ProjectScope(options, new ProjectRegistry(options.Workspace).Get(scope.Project.Key)!));
    }

    /// <summary>
    /// Problems of the model ids the settings page writes (roles.triage/implementer/reviewer.model, pool.master.model),
    /// each naming its key and the allowed form. Null means the claude CLI's default and is always fine.
    /// </summary>
    public static IReadOnlyList<string> ModelProblems(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var values = new[] { config.Roles?.Triage?.Model, config.Roles?.Implementer?.Model, config.Roles?.Reviewer?.Model, config.Pool?.Master?.Model };
        return [.. ModelIds.Keys.Zip(values).Select(p => ModelIds.Problem(p.First, p.Second)).OfType<string>()];
    }

    /// <summary>
    /// The branch name problem that <see cref="ConfigLoader.Validate"/> does not report: a template whose sample branch git
    /// would refuse. The placeholder and {id} problems come from <see cref="NamingTemplates.Validate"/> there.
    /// </summary>
    public static IReadOnlyList<string> LegalBranchProblems(AutopilotConfig config) =>
        [.. NamingViews.Problems(config).Where(p => p.Contains("which git refuses", StringComparison.Ordinal))];

    /// <summary>Allowed range of each gate limit when it is saved: files 1 to 200, lines 10 to 5000, whole numbers.</summary>
    public static readonly IReadOnlyList<(string Field, int Min, int Max)> GateLimitRanges =
    [
        ("gate.maxFilesChanged", 1, 200),
        ("gate.maxSourceLinesChanged", 10, 5000),
    ];

    /// <summary>
    /// Range and whole-number problems of the gate limits the person changed. A value equal to the one in the
    /// current config is left alone, so an old config with an out-of-range limit still saves.
    /// </summary>
    public static IReadOnlyList<string> GateLimitProblems(ProjectDraft draft, GateConfig current)
    {
        var problems = new List<string>();
        var values = new[] { draft.MaxFilesChanged, draft.MaxSourceLinesChanged };
        var olds = new[] { current.MaxFilesChanged, current.MaxSourceLinesChanged };
        for (var i = 0; i < GateLimitRanges.Count; i++)
        {
            var (field, min, max) = GateLimitRanges[i];
            var value = values[i];
            if (value == olds[i])
            {
                continue;
            }

            if (double.IsNaN(value) || double.IsInfinity(value) || value != Math.Floor(value))
            {
                problems.Add($"{field} must be a whole number.");
            }
            else if (value < min || value > max)
            {
                problems.Add($"{field} must be between {min} and {max}.");
            }
        }

        return problems;
    }

    private static List<(string Field, int Old, int New)> GateLimitChanges(GateConfig before, GateConfig after)
    {
        var changes = new List<(string, int, int)>();
        if (before.MaxFilesChanged != after.MaxFilesChanged)
        {
            changes.Add(("gate.maxFilesChanged", before.MaxFilesChanged, after.MaxFilesChanged));
        }

        if (before.MaxSourceLinesChanged != after.MaxSourceLinesChanged)
        {
            changes.Add(("gate.maxSourceLinesChanged", before.MaxSourceLinesChanged, after.MaxSourceLinesChanged));
        }

        return changes;
    }

    /// <summary>Problems that must be fixed before any check runs, in plain words.</summary>
    private List<CheckLine> Early(int step, ProjectDraft draft)
    {
        var lines = new List<CheckLine>();
        if (step is 1 or LastStep)
        {
            if (string.IsNullOrWhiteSpace(draft.RepositoryFolder) || SafeFolder(draft.RepositoryFolder) is null)
            {
                lines.Add(new CheckLine(CheckLine.Fail, "folder", $"There is no folder \"{draft.RepositoryFolder}\".",
                    "Type the full path of the folder that holds the repository (the one with the .git folder inside)."));
            }
            else
            {
                lines.Add(new CheckLine(CheckLine.Ok, "folder", FullFolder(draft.RepositoryFolder)));
            }

            if (string.IsNullOrWhiteSpace(draft.Key) || !ProjectRegistry.IsValidKey(draft.Key))
            {
                lines.Add(new CheckLine(CheckLine.Fail, "project key", ProjectRegistry.InvalidKeyMessage(draft.Key), "Use a short name such as \"shop-api\"."));
            }
        }

        if (step is 3 or LastStep && draft.WritablePaths.All(string.IsNullOrWhiteSpace))
        {
            lines.Add(new CheckLine(CheckLine.Fail, "writable paths", "No path is listed, so the agent could not change anything.",
                "Add the folders the agent may change, one pattern per line, for example src/** and tests/**."));
        }

        if (step is 4 or LastStep)
        {
            lines.AddRange(TaskSourceLines(draft));
        }

        if (step is 5 or LastStep)
        {
            var config = draft.ApplyTo(new AutopilotConfig());
            var problems = ConfigLoader.Validate(config).Where(p => p.StartsWith("identity", StringComparison.Ordinal)).ToList();
            lines.Add(problems.Count == 0
                ? new CheckLine(CheckLine.Ok, "identity", $"{draft.Identity.Name} <{draft.Identity.Email}>")
                : new CheckLine(CheckLine.Fail, "identity", string.Join(" ", problems), "Give a short name and an address without spaces."));
        }

        return lines;
    }

    private IEnumerable<CheckLine> TaskSourceLines(ProjectDraft draft)
    {
        if (draft.TaskSource == ProjectRegistry.LocalSource)
        {
            yield return new CheckLine(CheckLine.Ok, "task source", "Local tasks: you write them here, nothing is sent anywhere.");
            yield break;
        }

        if (draft.TaskSource != ProjectRegistry.AzureDevOpsSource)
        {
            yield return new CheckLine(CheckLine.Fail, "task source", $"\"{draft.TaskSource}\" is not a task source.", "Choose local tasks or Azure DevOps.");
            yield break;
        }

        foreach (var problem in SecretProblems(draft))
        {
            yield return new CheckLine(CheckLine.Fail, "environment", problem,
                "Type only the NAME of the environment variable. Set its value in your operating system, never here.");
        }

        var names = draft.Ado.Auth switch
        {
            "service-principal" => new[] { draft.Ado.TenantVariable, draft.Ado.ClientIdVariable, draft.Ado.ClientSecretVariable },
            "az" => [],
            _ => new[] { draft.Ado.TokenVariable },
        };
        foreach (var name in names.Where(n => VariableNamePattern().IsMatch(n)))
        {
            var isSet = !string.IsNullOrEmpty(options.Environment(name));
            yield return isSet
                ? new CheckLine(CheckLine.Ok, "environment", $"{name} is set on this computer (its value is not read into the UI)")
                : new CheckLine(CheckLine.Fail, "environment", $"{name} is not set for the process that runs the UI.",
                    $"Set the variable {name} to your access token in your operating system, then start 'autopilot ui' again.");
        }
    }

    /// <summary>Environment variable fields must hold names. A pasted token would be stored in the settings file, so it is refused.</summary>
    public static IReadOnlyList<string> SecretProblems(ProjectDraft draft)
    {
        if (draft.TaskSource != ProjectRegistry.AzureDevOpsSource)
        {
            return [];
        }

        var problems = new List<string>();
        foreach (var (label, value) in new[]
        {
            ("token variable", draft.Ado.TokenVariable), ("tenant variable", draft.Ado.TenantVariable),
            ("client id variable", draft.Ado.ClientIdVariable), ("client secret variable", draft.Ado.ClientSecretVariable),
        })
        {
            if (!VariableNamePattern().IsMatch(value ?? string.Empty))
            {
                problems.Add($"The {label} must be an environment variable NAME that starts with AUTOPILOT_ (for example AUTOPILOT_ADO_PAT), not a token or password.");
            }
        }

        return problems;
    }

    private async Task<IReadOnlyList<CheckLine>> RunDoctorAsync(ProjectDraft draft, string folder, bool skipBuild, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), "autopilot-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var current = TryLoadExisting(draft.Key) ?? new AutopilotConfig();
            var config = draft.ApplyTo(current);
            Directory.CreateDirectory(Path.Combine(temp, "tasks"));
            Directory.CreateDirectory(Path.Combine(temp, "out"));
            ConfigLoader.Save(config, folder, temp);
            var lines = await options.Checker.RunAsync(new SetupCheckRequest(folder, temp, skipBuild), ct).ConfigureAwait(false);
            return [.. lines.Select(l => l with
            {
                Detail = l.Name == "config" && l.Status == CheckLine.Ok ? "The settings are valid." : DropLogPointer(l.Detail),
                Fix = PlainFix(l),
            })];
        }
        finally
        {
            try
            {
                Directory.Delete(temp, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temp folder is harmless.
            }
        }
    }

    /// <summary>
    /// Compares the gate limits with the last merged changes on the base branch. A limit the history does not fit
    /// is a warning, never a failure; a short history or a branch that cannot be read only says so.
    /// </summary>
    private async Task<IReadOnlyList<CheckLine>> GateHistoryLinesAsync(ProjectDraft draft, string folder, CancellationToken ct)
    {
        var gate = draft.ApplyTo(TryLoadExisting(draft.Key) ?? new AutopilotConfig()).Gate;
        var branch = draft.BaseBranch.Trim();
        return GateHistoryLines(await HistoryChangesAsync(draft, folder, ct).ConfigureAwait(false), gate, branch);
    }

    /// <summary>The last merged changes on the draft's base branch; empty when the branch cannot be read.</summary>
    private async Task<IReadOnlyList<ChangeSize>> HistoryChangesAsync(ProjectDraft draft, string folder, CancellationToken ct)
    {
        var gate = draft.ApplyTo(TryLoadExisting(draft.Key) ?? new AutopilotConfig()).Gate;
        var branch = draft.BaseBranch.Trim();
        ResolvedBranch? resolved;
        try
        {
            resolved = await new GitClient(folder).ResolveBranchAsync(branch, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            resolved = null;
        }

        return resolved is null ? [] : await GateHistory.ReadAsync(folder, resolved.Commit, gate.TestPaths, GateHistory.DefaultCount, ct).ConfigureAwait(false);
    }

    /// <summary>The "gate limits" lines for the given history: one warning per limit the history does not fit.</summary>
    public static IReadOnlyList<CheckLine> GateHistoryLines(IReadOnlyList<ChangeSize> changes, GateConfig gate, string branch)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(gate);
        if (changes.Count < GateHistory.MinimumChanges)
        {
            return [new CheckLine(CheckLine.Skip, GateLimitsCheck,
                $"Only {changes.Count} merged change{(changes.Count == 1 ? "" : "s")} on {branch}; at least {GateHistory.MinimumChanges} are needed to compare the limits with the history.")];
        }

        var hints = GateHistory.Hints(changes, gate);
        if (hints.Count == 0)
        {
            return [new CheckLine(CheckLine.Ok, GateLimitsCheck,
                $"The last {changes.Count} merged changes on {branch} fit the limits: 9 in 10 touch at most {GateHistory.Percentile90(changes.Select(c => c.SourceFiles))} files and {GateHistory.Percentile90(changes.Select(c => c.SourceLines))} source lines (tests not counted).")];
        }

        return [.. hints.Select(h => new CheckLine(CheckLine.Warn, GateLimitsCheck,
            $"9 in 10 of the last {h.Changes} merged changes on {branch} have up to {h.Percentile90} {h.What} (90th percentile), but {h.Field} is {h.Limit}. " +
            "A change over the limit goes to a person (needs-human), so many tasks of this size would stop there.",
            $"History suggests {h.Field} = {h.Suggested}. Raise it in the gate limits above if changes of that size are normal here."))];
    }

    private const string GateLimitsCheck = "gate limits";

    private AutopilotConfig? TryLoadExisting(string key)
    {
        var record = string.IsNullOrWhiteSpace(key) || !ProjectRegistry.IsValidKey(key) ? null : new ProjectRegistry(options.Workspace).Get(key);
        if (record is null)
        {
            return null;
        }

        try
        {
            return ConfigLoader.Load(record.RepositoryFolder, options.Workspace.ProjectFolder(key));
        }
        catch (ConfigException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Required(int step) => step switch
    {
        1 => ["folder", "git repository", "base branch"],
        2 => ["build command", "test command"],
        3 => ["writable paths"],
        5 => ["identity", "config"],
        LastStep => ["folder", "git repository", "base branch", "build command", "test command", "writable paths", "identity", "config"],
        _ => [],
    };

    private static bool Belongs(int step, string name) =>
        StepChecks.TryGetValue(step, out var names)
        && names.Any(n => name.Equals(n, StringComparison.Ordinal) || (n == "azure devops" && name.StartsWith("azure devops", StringComparison.Ordinal)));

    /// <summary>Doctor's fixes name files and commands; the page speaks in terms of its own fields.</summary>
    public static string? PlainFix(CheckLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Status is not (CheckLine.Fail or CheckLine.Warn) || line.Fix is null)
        {
            return line.Fix;
        }

        return line.Name switch
        {
            "git repository" => "Choose the folder that has the .git folder inside (the top of the repository), and make sure it is committed.",
            // A warning means the branch exists, but only as a remote-tracking branch; doctor's fix is the command that creates the local one.
            "base branch" when line.Status == CheckLine.Warn =>
                $"Nothing is wrong with the name: the branch exists only as a remote copy, and that copy is used. To work from a local branch, create it from the remote copy with '{line.Fix}'.",
            "base branch" => "Use the name of a branch that exists in that repository, for example main. If it only exists on the server, run 'git fetch' first.",
            "writable paths" => "Change the writable paths above so that each one points at a folder or file that exists in the repository.",
            "context" => "Commit the listed context files to the base branch, or remove them from the context list.",
            "build command" => "Make the build pass on the base branch, or change the build command above.",
            "test command" or "build command" or "setup command" when FailureExplainer.Cause(line.Detail) is { } cause => cause.Fix,
            "test command" => "Make the tests pass on the base branch, or change the test command above.",
            "config" => "Fix the value the line above names. It may be in an earlier step; the build and tests cannot be checked until the settings are valid.",
            _ when MentionsFiles(line.Fix) && line.Name.StartsWith("azure devops", StringComparison.Ordinal) =>
                "Fix the Azure DevOps values in this step (organization, project, repository, query or the variable names), then check again.",
            _ when MentionsFiles(line.Fix) => "Fix the value in this step and run the check again.",
            _ => line.Fix,
        };
    }

    /// <summary>The checks write their logs into a temporary folder that is deleted afterwards, so a pointer to a log file would lead nowhere.</summary>
    private static string DropLogPointer(string detail) =>
        string.Join('\n', detail.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Where(line => !line.TrimStart().StartsWith("Full log:", StringComparison.Ordinal)));

    /// <summary>True when a fix names the settings file or a command line, which the page does not show.</summary>
    private static bool MentionsFiles(string fix) =>
        fix.Contains(".autopilot", StringComparison.Ordinal) || fix.Contains("'autopilot", StringComparison.Ordinal)
        || fix.Contains("--project", StringComparison.Ordinal) || fix.Contains("commands.", StringComparison.Ordinal);

    private static string NameOf(ProjectDraft draft) => string.IsNullOrWhiteSpace(draft.DisplayName) ? draft.Key : draft.DisplayName.Trim();

    private static string FullFolder(string folder) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(folder) ? throw new ArgumentException("Choose the repository folder first.") : folder.Trim());

    private static string? SafeFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(folder.Trim());
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string SuggestKey(string folder)
    {
        var name = Path.GetFileName(folder.TrimEnd('\\', '/')).ToLowerInvariant();
        name = Regex.Replace(name, "[^a-z0-9_-]+", "-").Trim('-', '_');
        if (name.Length > ProjectRegistry.MaxKeyLength)
        {
            name = name[..ProjectRegistry.MaxKeyLength];
        }

        return ProjectRegistry.IsValidKey(name) ? name : "project";
    }

    [GeneratedRegex("^AUTOPILOT_[A-Za-z0-9_]{1,80}$")]
    private static partial Regex VariableNamePattern();
}

/// <summary>The setup was refused. <see cref="Problems"/> lists every reason in plain words (HTTP 400).</summary>
public sealed class SetupRefusedException(IReadOnlyList<string> problems)
    : Exception("The project was not saved: " + string.Join(" ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}
