using System.CommandLine;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.AzureDevOps;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.Prompts;
using Autopilot.Core.Workspace;
using Autopilot.Diagnostics;

namespace Autopilot.Cli.Commands;

public enum CheckStatus
{
    Ok,
    Fail,
    Skip,

    /// <summary>Works, but a person should know something. Does not fail doctor.</summary>
    Warn,
}

/// <summary>One doctor line: what was checked, the result, and what to do when it failed.</summary>
public sealed record CheckResult(CheckStatus Status, string Name, string Detail, string? Fix = null);

/// <summary>How doctor runs.</summary>
public sealed partial record DoctorOptions
{
    /// <summary>Do not run the build and test commands.</summary>
    public bool SkipBuild { get; init; }

    /// <summary>
    /// Run the build and test commands in the project folder instead of on a clean checkout of the base
    /// commit (the default, which is what the gate does).
    /// </summary>
    public bool InPlace { get; init; }

    /// <summary>Workspace folder with the project's settings, tasks and out/. Null means <c>.autopilot/</c> in the project.</summary>
    public string? DataFolder { get; init; }

    /// <summary>False skips the dotnet, git and claude version checks.</summary>
    public bool CheckTools { get; init; } = true;

    /// <summary>Folder for the clean checkout. Null means the per-user default outside the project.</summary>
    public string? WorktreeRoot { get; init; }

    /// <summary>Tells whether the process runs under a redirected %LOCALAPPDATA% (an app container). Null checks the real process.</summary>
    public Func<bool>? AppContainerDetector { get; init; }

    /// <summary>
    /// Reads one git config value for a repository (repository root, key) and returns null when it is unset.
    /// Null uses <see cref="DoctorCommand.ReadGitConfigAsync"/> (<c>git config --get</c>, read only).
    /// </summary>
    public Func<string, string, CancellationToken, Task<string?>>? GitConfigReader { get; init; }

    /// <summary>Tells whether doctor runs on Windows. Null checks the real platform.</summary>
    public Func<bool>? IsWindows { get; init; }

    /// <summary>How often the build and test step prints an elapsed-time line. Null means 30 seconds.</summary>
    public TimeSpan? ProgressInterval { get; init; }

    /// <summary>The stored integration branch of the project (the one the pool merges into). Null when there is none yet.</summary>
    public string? IntegrationBranch { get; init; }

    /// <summary>The commits recorded when tasks were merged into <see cref="IntegrationBranch"/>; with them doctor can tell a left-over branch.</summary>
    public IReadOnlyList<string> IntegrationMerges { get; init; } = [];

    /// <summary>The tasks merged into the stored integration branch, with their commits (task 916).</summary>
    public IReadOnlyList<Autopilot.Core.Pool.IntegrationMerge> IntegrationMergeRecords { get; init; } = [];

    /// <summary>The schema version of the workspace database (ADR 0201). Null skips the check (no workspace yet).</summary>
    public WorkspaceSchemaInfo? WorkspaceSchema { get; init; }

    /// <summary>Reads an environment variable for the runner check (the key of an api runner). Null: the real environment. For tests.</summary>
    public Func<string, string?>? GetEnvironmentVariable { get; init; }

    /// <summary>The ids of prompt schedules that only run <c>task close-merged</c>; the built-in released check replaced them (ADR 0110). Doctor suggests removing each.</summary>
    public IReadOnlyList<string> CloseMergedSchedules { get; init; } = [];
    public string? ProjectKey { get; init; }

    /// <summary>The workspace home folder to check (ADR 0129). Null means <see cref="Autopilot.Core.Knowledge.HomeKnowledge.Folder"/>.</summary>
    public string? HomeFolder { get; init; }

    /// <summary>The workspace sign-ins to check, one line each (ADR 0074). Null skips the check (the web UI shows its own account card).</summary>
    public IReadOnlyList<ClaudeSignIn>? SignIns { get; init; }

    /// <summary>Called with the name of a sign-in the check found signed in: a lost login of it is over and it takes runs again (ADR 0074).</summary>
    public Action<string>? SignInSeen { get; init; }

    /// <summary>Checks one sign-in with a real Claude Code call. Null uses <see cref="Autopilot.ClaudeCode.ClaudeAuth.StatusAsync"/>.</summary>
    public Func<ClaudeSignIn, CancellationToken, Task<Autopilot.ClaudeCode.ClaudeAuthStatus>>? SignInChecker { get; init; }

    /// <summary>Reads the open issues for the intake label check. Null skips the check.</summary>
    public Autopilot.Core.Intake.IGitHubIssueReader? IssueReader { get; init; }

    /// <summary>Reads the review rules of the GitHub base branch. Null skips the check.</summary>
    public Autopilot.Core.Intake.IGitHubBranchRulesReader? BranchRulesReader { get; init; }

    /// <summary>Starts git and gh for the check of the github publisher (tests pass a fake). Null: the real process runner when <see cref="CheckTools"/> is on, else the check is skipped.</summary>
    public Autopilot.Core.Intake.GhProcessRun? GitHubRun { get; init; }

    /// <summary>Where doctor looks for the <c>sandbox.runAs</c> credential. Null uses Windows Credential Manager.</summary>
    public Autopilot.Core.Process.ICredentialStore? CredentialStore { get; init; }
}

/// <summary><c>autopilot doctor [--skip-build] [--in-place]</c>: checks every part of the setup.</summary>
public static partial class DoctorCommand
{
    private static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Most lines of a failed build or test shown in the doctor output.</summary>
    public const int MaxExcerptLines = 300;

    /// <summary>Name of the clean checkout doctor builds in (internal names start with '@').</summary>
    public const string CheckoutName = "doctor";

    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var skipBuild = new Option<bool>("--skip-build") { Description = "Do not run the build and test commands." };
        var inPlace = new Option<bool>("--in-place")
        {
            Description = "Run the build and test commands in the project folder instead of on a clean checkout of the base commit (the default, like the gate).",
        };
        var command = new Command("doctor", "Check the tools, the project and the settings. Prints OK, FAIL, WARN or SKIP for each check.") { skipBuild, inPlace };
        command.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var project = target.RepoRoot;
            var options = new DoctorOptions
            {
                SkipBuild = parse.GetValue(skipBuild),
                InPlace = parse.GetValue(inPlace),
                CheckTools = context.DoctorChecksTools,
                WorktreeRoot = context.WorktreeRoot,
                DataFolder = target.DataFolder,
                AppContainerDetector = context.AppContainerDetector,
                SignIns = context.DoctorChecksTools ? new ClaudeSignIns(new WorkspaceSettings(target.Workspace ?? projectOption.OpenWorkspace(parse))).List() : null,
                SignInSeen = context.DoctorChecksTools
                    ? name => new ClaudeSignInRotation(target.Workspace ?? projectOption.OpenWorkspace(parse)).ClearLostLogin(name)
                    : null,
                IntegrationBranch = target.Project is { } registered && target.Workspace is { } workspace
                    ? Autopilot.Core.Pool.IntegrationService.StoredBranch(workspace, registered.Key)
                    : null,
                ProjectKey = target.Project?.Key,
                GitHubRun = context.GitHubRun,
                WorkspaceSchema = target.Workspace is { } schemaWorkspace ? WorkspaceSchemaInfo.Read(schemaWorkspace) : null,
                AutopilotMode = target.Workspace is { } modeWorkspace ? new WorkspaceSettings(modeWorkspace).AutopilotModeValue() : null,
                BranchRulesReader = context.BranchRulesReader ?? (context.DoctorChecksTools ? new Autopilot.Core.Intake.GhCliBranchRulesReader() : null),
                IssueReader = context.IssueReader ?? (context.DoctorChecksTools ? new Autopilot.Core.Intake.DefaultIssueReader() : null),
                CloseMergedSchedules = target.Project is { } scheduled && target.Workspace is { } scheduleWorkspace
                    ? [.. new Autopilot.Core.Scheduling.PromptScheduleStore(scheduleWorkspace, scheduled.Key).List()
                        .Where(s => s.Kind is null && s.EventKind is null && s.Prompt.Contains("task close-merged", StringComparison.Ordinal)).Select(s => s.Id)]
                    : [],
                IntegrationMerges = target.Project is { } merged && target.Workspace is { } mergedWorkspace
                    ? Autopilot.Core.Pool.IntegrationService.StoredMergeCommits(mergedWorkspace, merged.Key)
                    : [],
                IntegrationMergeRecords = target.Project is { } recorded && target.Workspace is { } recordedWorkspace
                    ? Autopilot.Core.Pool.IntegrationService.StoredMerges(recordedWorkspace, recorded.Key)
                    : [],
            };
            var results = await WithScheduleChecksAsync(await RunChecksAsync(project, options, context.Out, ct).ConfigureAwait(false), target.Workspace, context, ct).ConfigureAwait(false);
            var failed = results.Count(r => r.Status == CheckStatus.Fail);
            if (target.Project is { } doctorProject && target.Workspace is { } doctorWorkspace)
            {
                DoctorLastRun.Save(doctorWorkspace, doctorProject.Key, new DoctorLastRun(DateTimeOffset.UtcNow, failed));
            }

            await context.Out.WriteLineAsync().ConfigureAwait(false);
            await context.Out.WriteLineAsync(Summary(results)).ConfigureAwait(false);
            await context.Out.WriteLineAsync(failed == 0
                ? "All checks passed."
                : $"{failed} check(s) failed. Fix them and run 'autopilot doctor' again.").ConfigureAwait(false);
            return failed == 0 ? ExitCodes.Ok : ExitCodes.Failure;
        });
        return command;
    }

    /// <summary>
    /// WARN when the GitHub intake is on and open issues carry none of <c>intake.github.labels</c>, so the intake never
    /// imports them. Null when the intake is off or not set up; SKIP when GitHub cannot be read.
    /// </summary>
    public static async Task<CheckResult?> IntakeLabelCheckAsync(GithubIntakeConfig config, Autopilot.Core.Intake.IGitHubIssueReader reader, CancellationToken ct)
    {
        const string name = "intake: issues without a configured label";
        if (!config.Enabled || !GithubIntakeConfig.IsRepository(config.Repository?.Trim()) || config.Labels.Count == 0)
        {
            return null;
        }

        try
        {
            var numbers = await reader.ListUnlabelledAsync(config.Repository!.Trim(), config.Labels, ct).ConfigureAwait(false);
            return numbers.Count == 0
                ? new CheckResult(CheckStatus.Ok, name, "every open issue has a configured label")
                : new CheckResult(CheckStatus.Warn, name, Autopilot.Core.Intake.GitHubIntakeReport.NoLabelSentence(numbers),
                    "add a label to each issue, or add the label to intake.github.labels");
        }
        catch (Autopilot.Core.Intake.IntakeReadException ex)
        {
            return new CheckResult(CheckStatus.Skip, name, ex.Message);
        }
    }

    /// <summary>Name of the doctor line about the review rule of the GitHub base branch.</summary>
    public const string GitHubBaseReviewCheckName = "github base branch review";

    /// <summary>
    /// OK when a ruleset or classic protection requires at least one approving review before a merge into the base branch,
    /// WARN when none does, SKIP when gh cannot read the rules. Null (no line) when the remote is not GitHub. Reads only.
    /// </summary>
    public static async Task<CheckResult?> GitHubBaseReviewCheckAsync(string? remoteUrl, string baseBranch, Autopilot.Core.Intake.IGitHubBranchRulesReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (string.IsNullOrWhiteSpace(remoteUrl)
            || Autopilot.Core.Analysis.RemoteUrl.Parse("remote", remoteUrl) is not { Kind: Autopilot.Core.Analysis.RemoteUrl.GitHub, Project: { } owner, Repository: { } repo })
        {
            return null;
        }

        const string name = GitHubBaseReviewCheckName;
        try
        {
            var approvals = await reader.RequiredApprovalsAsync(owner, repo, baseBranch, ct).ConfigureAwait(false);
            return approvals >= 1
                ? new CheckResult(CheckStatus.Ok, name, $"{baseBranch} of {owner}/{repo} requires {approvals} approving review(s) before a merge")
                : new CheckResult(CheckStatus.Warn, name,
                    $"no rule of {baseBranch} in {owner}/{repo} requires an approving review, so a merge into {baseBranch} needs no person",
                    $"On GitHub open Settings > Rules > Rulesets > New branch ruleset, target the branch {baseBranch}, tick 'Require a pull request before merging' and set 'Required approvals' to at least 1. Doctor only reads; it never changes branch protection.");
        }
        catch (Exception ex) when (ex is Autopilot.Core.Intake.IntakeReadException or System.Text.Json.JsonException)
        {
            return new CheckResult(CheckStatus.Skip, name, $"the rules of {baseBranch} could not be read: {ex.Message}");
        }
    }

    /// <summary>The closing line: how many checks ended OK, WARN, FAIL and SKIP.</summary>
    public static string Summary(IReadOnlyList<CheckResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        int Count(CheckStatus s) => results.Count(r => r.Status == s);
        return $"Summary: {Count(CheckStatus.Ok)} OK, {Count(CheckStatus.Warn)} WARN, {Count(CheckStatus.Fail)} FAIL, {Count(CheckStatus.Skip)} SKIP";
    }

    /// <summary>Runs a slow step and prints "still running ... (elapsed)" every interval until it ends.</summary>
    private static async Task<T> WithProgressAsync<T>(TextWriter output, TimeSpan interval, string what, Func<Task<T>> step, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ticker = Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(interval);
                while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                {
                    await output.WriteLineAsync($"  ... still {what} ({started.Elapsed.TotalSeconds:0}s elapsed)").ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);
        try
        {
            return await step().ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await ticker.ConfigureAwait(false);
        }
    }

    /// <summary>Runs every check, printing each line as soon as it is known.</summary>
    public static Task<IReadOnlyList<CheckResult>> RunChecksAsync(string projectRoot, bool skipBuild, TextWriter output, CancellationToken ct, bool checkTools = true) =>
        RunChecksAsync(projectRoot, new DoctorOptions { SkipBuild = skipBuild, CheckTools = checkTools }, output, ct);

    /// <summary>Runs every check, printing each line as soon as it is known.</summary>
    public static async Task<IReadOnlyList<CheckResult>> RunChecksAsync(string projectRoot, DoctorOptions options, TextWriter output, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        var results = new List<CheckResult>();
        async Task Report(CheckResult result)
        {
            results.Add(result);
            await output.WriteLineAsync(Format(result)).ConfigureAwait(false);
        }

        // The stack decides which tools are needed: dotnet for .NET, node and the package manager for a front end.
        var facts = Directory.Exists(projectRoot) ? StackProfile.Read(projectRoot) : null;
        var tools = facts?.Tools ?? [new ToolRequirement("dotnet", "dotnet --version", null, "default", "Install the .NET 10 SDK from https://dot.net.")];
        if (options.CheckTools)
        {
            foreach (var tool in tools)
            {
                await Report(await ToolCheckAsync(tool, projectRoot, ct).ConfigureAwait(false)).ConfigureAwait(false);
            }

            await Report(await ToolCheckAsync("git", "git --version", "Install git from https://git-scm.com and make sure it is on PATH.", projectRoot, ct).ConfigureAwait(false)).ConfigureAwait(false);
            var claudeCheck = await ToolCheckAsync("claude", "claude --version",
                "Install Claude Code (https://docs.claude.com/en/docs/claude-code) and sign in once by running 'claude'.", projectRoot, ct).ConfigureAwait(false);
            await Report(claudeCheck).ConfigureAwait(false);
            if (ClaudeVersionCheck(claudeCheck) is { } untested)
            {
                await Report(untested).ConfigureAwait(false);
            }
        }
        else
        {
            await Report(new CheckResult(CheckStatus.Skip, "tools", $"{string.Join(", ", tools.Select(t => t.Name))}, git and claude were not checked")).ConfigureAwait(false);
        }

        await Report(AppContainerCheck((options.AppContainerDetector ?? AppContainer.Detect)())).ConfigureAwait(false);

        foreach (var signIn in options.SignIns ?? [])
        {
            var checkedSignIn = await SignInCheckAsync(signIn, options.SignInChecker, ct).ConfigureAwait(false);
            if (checkedSignIn.Status == CheckStatus.Ok)
            {
                options.SignInSeen?.Invoke(signIn.Name);
            }

            await Report(checkedSignIn).ConfigureAwait(false);
        }

        // Git repository.
        var repoRoot = await GitClient.FindRepositoryRootAsync(projectRoot, ct).ConfigureAwait(false);
        var isRepoRoot = repoRoot is not null && SamePath(repoRoot, projectRoot);
        if (repoRoot is null)
        {
            await Report(new CheckResult(CheckStatus.Fail, "git repository", $"{projectRoot} is not in a git repository.", "Run 'git init' and commit your code, or pass --project <repository root>.")).ConfigureAwait(false);
        }
        else if (!isRepoRoot)
        {
            await Report(new CheckResult(CheckStatus.Fail, "git repository", $"{projectRoot} is inside {repoRoot}, not its root.", $"Run Autopilot from the repository root: --project \"{repoRoot}\".")).ConfigureAwait(false);
        }
        else
        {
            await Report(new CheckResult(CheckStatus.Ok, "git repository", repoRoot)).ConfigureAwait(false);
        }

        await Report(await LongPathsCheckAsync(isRepoRoot ? projectRoot : null, (options.IsWindows ?? OperatingSystem.IsWindows)(),
            options.GitConfigReader ?? ReadGitConfigAsync, ct).ConfigureAwait(false)).ConfigureAwait(false);

        // Config.
        AutopilotConfig? config = null;
        var configProblem = "needs a valid config";
        try
        {
            var loaded = ConfigLoader.Load(projectRoot, options.DataFolder);
            var problems = ConfigLoader.Validate(loaded);
            if (problems.Count > 0)
            {
                configProblem = $"needs a valid config; the setting to fix: {problems[0]}";
            }
            if (problems.Count == 0)
            {
                config = loaded;
                await Report(new CheckResult(CheckStatus.Ok, "config", ConfigLoader.ConfigPath(projectRoot, options.DataFolder))).ConfigureAwait(false);
            }
            else
            {
                await Report(new CheckResult(CheckStatus.Fail, "config", string.Join(Environment.NewLine + "        ", problems), "Edit .autopilot/autopilot.json; .autopilot/README.md explains each setting.")).ConfigureAwait(false);
            }
        }
        catch (ConfigException ex)
        {
            await Report(new CheckResult(CheckStatus.Fail, "config", ex.Message, "Run 'autopilot init', or fix the JSON in .autopilot/autopilot.json.")).ConfigureAwait(false);
        }

        if (options.DataFolder is not null && SettingsDriftCheck(projectRoot, options.DataFolder) is { } drift)
        {
            await Report(drift).ConfigureAwait(false);
        }

        if (options.DataFolder is not null && WorkspaceHistory.ForSettingsFile(ConfigLoader.ConfigPath(projectRoot, options.DataFolder)) is { } versioned)
        {
            var status = versioned.History.Status();
            await Report(status.Versioned
                ? new CheckResult(CheckStatus.Ok, "settings history", "the workspace settings are versioned in " + versioned.History.Root)
                : new CheckResult(CheckStatus.Warn, "settings history", "workspace settings are not versioned: " + status.Reason,
                    "Fix the reason above; the next settings save tries again. 'autopilot workspace history' shows what is recorded.")).ConfigureAwait(false);
        }

        if (options.WorkspaceSchema is { } schema) { await Report(SchemaCheck(schema)).ConfigureAwait(false); }
        // Base branch: a local branch, origin/<base> when the local one is only behind it, or a remote-tracking one (accepted with a note).
        ResolvedBranch? baseBranch = null;
        BaseResolution? resolution = null;
        GitClient? git = isRepoRoot ? new GitClient(projectRoot) : null;
        if (config is null || git is null)
        {
            await Report(new CheckResult(CheckStatus.Skip, "base branch", git is null && config is not null ? "needs a git repository" : configProblem)).ConfigureAwait(false);
        }
        else
        {
            resolution = await git.ResolveBaseAsync(config.BaseBranch, config.Remote, ct).ConfigureAwait(false);
            baseBranch = resolution?.Branch;
            if (baseBranch is null)
            {
                await Report(new CheckResult(CheckStatus.Fail, "base branch", $"branch \"{config.BaseBranch}\" does not exist, locally or as a remote-tracking branch",
                    $"Create it and commit to it, run 'git fetch' if it is on the server, or set baseBranch in .autopilot/autopilot.json.")).ConfigureAwait(false);
            }
            else if (baseBranch.RemoteNote is { } note && !resolution!.UsesOrigin)
            {
                await Report(new CheckResult(CheckStatus.Warn, "base branch", note, $"git branch {baseBranch.Name} {baseBranch.ShortRef}")).ConfigureAwait(false);
            }
            else
            {
                await Report(new CheckResult(CheckStatus.Ok, "base branch", $"{config.BaseBranch} ({Short(baseBranch.Commit)}{(resolution!.UsesOrigin ? $", from {config.Remote}/{config.BaseBranch}" : string.Empty)})")).ConfigureAwait(false);
                if (resolution.UsesOrigin)
                {
                    await Report(new CheckResult(CheckStatus.Warn, "base freshness",
                        $"{config.BaseBranch} is {resolution.Behind} commits behind {config.Remote}/{config.BaseBranch}; the checks and runs use {config.Remote}/{config.BaseBranch} ({Short(baseBranch.Commit)}) because the local branch has no commit of its own",
                        "Nothing is needed: runs use origin until the local branch catches up. Run 'git fetch' now and then to see newer commits.")).ConfigureAwait(false);
                }
                else if (resolution.StaleLocal)
                {
                    await Report(new CheckResult(CheckStatus.Warn, "base freshness",
                        $"{config.BaseBranch} is {resolution.Behind} commits behind {config.Remote}/{config.BaseBranch} and has {resolution.Ahead} commit(s) of its own; runs use the local {config.BaseBranch} ({Short(baseBranch.Commit)})",
                        $"Push the local commits or merge {config.Remote}/{config.BaseBranch} into {config.BaseBranch}, so the base contains the newer code.")).ConfigureAwait(false);
                }
            }
        }

        if (config is not null && isRepoRoot && options.BranchRulesReader is { } rulesReader)
        {
            var remoteUrl = await (options.GitConfigReader ?? ReadGitConfigAsync)(projectRoot, $"remote.{config.Remote}.url", ct).ConfigureAwait(false);
            if (await GitHubBaseReviewCheckAsync(remoteUrl, config.BaseBranch, rulesReader, ct).ConfigureAwait(false) is { } reviewCheck)
            {
                await Report(reviewCheck).ConfigureAwait(false);
            }
        }

        if (RunnerCheck(config, options.GetEnvironmentVariable) is { } runnerCheck)
        {
            await Report(runnerCheck).ConfigureAwait(false);
        }

        await Report(await IntegrationBranchCheckAsync(config, git, options.IntegrationBranch,
            options.WorktreeRoot ?? GitClient.DefaultWorktreeRoot(projectRoot), ct).ConfigureAwait(false)).ConfigureAwait(false);
        if (await IntegrationBehindCheckAsync(config, git, options.IntegrationBranch, options.IntegrationMerges, ct).ConfigureAwait(false) is { } behindCheck)
        {
            await Report(behindCheck).ConfigureAwait(false);
        }

        if (await IntegrationRemoteCheckAsync(config, git, options.IntegrationBranch, options.IntegrationMergeRecords, ct).ConfigureAwait(false) is { } remoteCheck)
        {
            await Report(remoteCheck).ConfigureAwait(false);
        }

        // Writable paths point at something that exists.
        if (config is not null)
        {
            var missing = config.WritablePaths.Where(p => !LiteralPrefixExists(projectRoot, p)).ToList();
            await Report(missing.Count == 0
                ? new CheckResult(CheckStatus.Ok, "writable paths", string.Join(", ", config.WritablePaths))
                : new CheckResult(CheckStatus.Fail, "writable paths", $"nothing exists for: {string.Join(", ", missing)}", "Fix writablePaths in .autopilot/autopilot.json.")).ConfigureAwait(false);

            if (facts is not null && TestFilesCheck(config, facts) is { } testFiles)
            {
                await Report(testFiles).ConfigureAwait(false);
            }

            await Report(await ContextCheckAsync(projectRoot, config, git, baseBranch, ct).ConfigureAwait(false)).ConfigureAwait(false);
            if (facts is not null && AgentCommandsCheck(config, facts) is { } agentCommands)
            {
                await Report(agentCommands).ConfigureAwait(false);
            }

            if (RepoAssetsCheck(projectRoot, config) is { } repoAssetsCheck)
            {
                await Report(repoAssetsCheck).ConfigureAwait(false);
            }

            if (await McpServersCheckAsync(projectRoot, config, ct).ConfigureAwait(false) is { } mcpCheck)
            {
                await Report(mcpCheck).ConfigureAwait(false);
            }

            await Report(NamingCheck(config)).ConfigureAwait(false);
            await Report(await AgentIdentityCheckAsync(projectRoot, config, isRepoRoot, options.GitConfigReader ?? ReadGitConfigAsync, ct).ConfigureAwait(false)).ConfigureAwait(false);
            await Report(RawApiCommandsCheck(config)).ConfigureAwait(false);
            if (AllowedCommandsOnPathCheck(config) is { } onPathCheck)
            {
                await Report(onPathCheck).ConfigureAwait(false);
            }

            if (SandboxCheck(config, options.CredentialStore ?? new Autopilot.Core.Process.CredentialStore()) is { } sandboxCheck)
            {
                await Report(sandboxCheck).ConfigureAwait(false);
            }
        }

        foreach (var id in options.CloseMergedSchedules)
        {
            await Report(new CheckResult(CheckStatus.Warn, "close-merged schedule", $"the schedule \"{id}\" runs an agent only to call task close-merged; the built-in released check now closes released tasks on every schedule tick, with no agent run",
                "autopilot schedule remove " + id + (options.ProjectKey is null ? string.Empty : " --project " + options.ProjectKey))).ConfigureAwait(false);
        }

        if (config is not null && options.IssueReader is { } issueReader
            && await IntakeLabelCheckAsync(config.Intake.Github, issueReader, ct).ConfigureAwait(false) is { } intakeCheck)
        {
            await Report(intakeCheck).ConfigureAwait(false);
        }

        foreach (var late in HomeAndStayHumanChecks(config, options))
        {
            await Report(late).ConfigureAwait(false);
        }

        // Build and tests.
        foreach (var check in await BuildAndTestChecksAsync(projectRoot, config, git, baseBranch, resolution, options, output, ct).ConfigureAwait(false))
        {
            await Report(check).ConfigureAwait(false);
        }

        // Modules.
        if (config is null)
        {
            await Report(new CheckResult(CheckStatus.Skip, "work items", configProblem)).ConfigureAwait(false);
        }
        else
        {
            var adoForItems = AzureDevOpsModule.IsSelected(config.Modules.WorkItems);
            var adoForPublisher = AzureDevOpsModule.IsSelected(config.Modules.Publisher);
            if (!adoForItems)
            {
                await Report(await WorkItemsCheckAsync(projectRoot, config.Modules.WorkItems.Type, ct, options.DataFolder).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (await LocalTasksCheckAsync(projectRoot, config.Modules.WorkItems.Type, ct, options.DataFolder).ConfigureAwait(false) is { } localTasks)
            {
                await Report(localTasks).ConfigureAwait(false);
            }

            if (Autopilot.Core.PullRequests.GitHubPublisher.IsSelected(config.Modules.Publisher))
            {
                foreach (var check in await GitHubPublisherChecksAsync(projectRoot, config, options.GitHubRun ?? (options.CheckTools ? Autopilot.Core.Process.ProcessRunner.RunAsync : null), ct).ConfigureAwait(false))
                {
                    await Report(check).ConfigureAwait(false);
                }
            }
            else if (!adoForPublisher)
            {
                await Report(PublisherCheck(config.Modules.Publisher.Type)).ConfigureAwait(false);
                if (await LocalPublisherOnGitHubCheckAsync(projectRoot, config, options.GitHubRun ?? (options.CheckTools ? Autopilot.Core.Process.ProcessRunner.RunAsync : null), ct).ConfigureAwait(false) is { } silentLocal)
                {
                    await Report(silentLocal).ConfigureAwait(false);
                }
            }

            if (adoForItems || adoForPublisher)
            {
                foreach (var check in await AzureDevOpsChecksAsync(projectRoot, config, adoForItems, adoForPublisher, ct).ConfigureAwait(false))
                {
                    await Report(check).ConfigureAwait(false);
                }
            }

            await Report(await DiagnosticsCheckAsync(projectRoot, config.Modules.Diagnostics, ct).ConfigureAwait(false)).ConfigureAwait(false);
        }

        return results;
    }

    public static string Format(CheckResult result)
    {
        var status = result.Status switch
        {
            CheckStatus.Ok => "OK  ",
            CheckStatus.Fail => "FAIL",
            CheckStatus.Warn => "WARN",
            _ => "SKIP",
        };
        var line = $"{status}  {result.Name}: {result.Detail}";
        return result.Fix is null || result.Status is not (CheckStatus.Fail or CheckStatus.Warn)
            ? line
            : $"{line}{Environment.NewLine}      Fix: {result.Fix}";
    }

    /// <summary>
    /// The lines of a build or test log a person should see first: lines that look like errors or
    /// failures (each once, in order), then the last lines of the log, at most <paramref name="max"/> in all. A log of at most <paramref name="max"/> lines is returned whole.
    /// </summary>
    public static IReadOnlyList<string> RelevantLines(string output, int max = MaxExcerptLines)
    {
        var lines = (output ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Trim().Length > 0)
            .ToList();
        // A log that fits is shown whole, in order: nothing is dropped from the middle.
        if (lines.Count <= max)
        {
            return lines;
        }

        var errors = lines
            .Where(l => ErrorLine().IsMatch(l) && !NotAnError().IsMatch(l))
            .Distinct(StringComparer.Ordinal)
            .Take(max)
            .ToList();
        var tail = lines.Where(l => !errors.Contains(l, StringComparer.Ordinal)).TakeLast(max - errors.Count).ToList();
        return errors.Count == 0 || tail.Count == 0 ? [.. errors, .. tail] : [.. errors, "[the lines in between are not shown]", .. tail];
    }

    [GeneratedRegex(@"\berror\b|\[FAIL\]|\bfailed\b|\bexception\b|\bFAILED\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"\b0\s+error|\bfailed:\s*0\b|warnaserror", RegexOptions.IgnoreCase)]
    private static partial Regex NotAnError();

    /// <summary>A warning when the process runs inside an app container (a redirected %LOCALAPPDATA%), OK otherwise.</summary>
    public static CheckResult AppContainerCheck(bool redirected) => redirected
        ? new CheckResult(CheckStatus.Warn, AppContainer.CheckName, AppContainer.WarningDetail, AppContainer.WarningFix)
        : new CheckResult(CheckStatus.Ok, AppContainer.CheckName, "not inside a packaged app; %LOCALAPPDATA% is not redirected");

    /// <summary>Name of the doctor line about the pool's integration branch.</summary>
    public const string IntegrationBranchCheckName = "integration branch";

    /// <summary>
    /// FAIL when the integration branch the pool merges into is checked out in a folder that is not the pool's own
    /// (ADR 0051): the merge step would refuse it after implement, review and gate. Reads git only.
    /// </summary>
    public static async Task<CheckResult> IntegrationBranchCheckAsync(AutopilotConfig? config, GitClient? git, string? branch, string worktreeRoot, CancellationToken ct)
    {
        const string Name = IntegrationBranchCheckName;
        if (config is null || git is null)
        {
            return new CheckResult(CheckStatus.Skip, Name, "needs a valid config and a git repository");
        }

        if (!config.Pool.Integration.Enabled)
        {
            return new CheckResult(CheckStatus.Skip, Name, "pool.integration is off");
        }

        if (branch is null || !await git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
        {
            return new CheckResult(CheckStatus.Skip, Name, "none yet; the next pool run creates it");
        }

        return await Autopilot.Core.Pool.IntegrationService.BusyFolderAsync(git, branch, worktreeRoot, ct).ConfigureAwait(false) is { } folder
            ? new CheckResult(CheckStatus.Fail, Name, Autopilot.Core.Pool.IntegrationBranchBusyException.Text(branch, folder),
                $"git -C \"{folder}\" switch --detach (or 'git worktree remove \"{folder}\"'). For a manual merge use a detached worktree; CONTRIBUTING.md, \"Integration and pool branches\", has the commands.")
            : new CheckResult(CheckStatus.Ok, Name, $"{branch} is not checked out in a folder of your own");
    }

    /// <summary>Name of the doctor line about the integration branch being behind its base branch.</summary>
    public const string IntegrationBehindCheckName = "integration branch freshness";

    /// <summary>
    /// WARN when the stored integration branch is behind its base branch (task 872), with the distance, whether it is left over
    /// from an earlier cycle, and the commands to catch up or start anew. Null (no line) when there is nothing to say. Reads git only.
    /// </summary>
    public static async Task<CheckResult?> IntegrationBehindCheckAsync(AutopilotConfig? config, GitClient? git, string? branch, IReadOnlyList<string> mergedCommits, CancellationToken ct)
    {
        if (config is null || git is null || branch is null || !config.Pool.Integration.Enabled)
        {
            return null;
        }

        var baseBranch = string.IsNullOrWhiteSpace(config.Pool.Integration.BaseBranch) ? config.BaseBranch : config.Pool.Integration.BaseBranch!;
        var stale = await Autopilot.Core.Pool.IntegrationService.StalenessAsync(git, config.Remote, branch, baseBranch, mergedCommits, string.Empty, ct).ConfigureAwait(false);
        return stale is null
            ? null
            : new CheckResult(CheckStatus.Warn, IntegrationBehindCheckName,
                $"{branch} is {stale.Behind} commit(s) behind {baseBranch}" + (stale.LeftOver ? "; every task merged into it has already reached the base, so it is left over from an earlier cycle" : string.Empty),
                "Run 'autopilot pool integration catch-up' to merge the base into it, or 'autopilot pool integration new' to start a new branch.");
    }

    /// <summary>Name of the doctor line about the integration branch and its remote copy.</summary>
    public const string IntegrationRemoteCheckName = "integration branch on the remote";

    /// <summary>
    /// Task 916 (ADR 0124): OK when the local integration branch equals its remote copy, WARN when it is ahead, not pushed yet, or
    /// the remote has commits it lacks, FAIL when the two have diverged. Null (no line) with integration off, no branch or no remote.
    /// Reads the refs as last fetched; nothing is fetched or changed.
    /// </summary>
    public static async Task<CheckResult?> IntegrationRemoteCheckAsync(AutopilotConfig? config, GitClient? git, string? branch, IReadOnlyList<Autopilot.Core.Pool.IntegrationMerge> merges, CancellationToken ct)
    {
        if (config is null || git is null || branch is null || !config.Pool.Integration.Enabled
            || await Autopilot.Core.Pool.IntegrationService.RemoteStateAsync(git, config.Remote, branch, merges, ct).ConfigureAwait(false) is not { } state)
        {
            return null;
        }

        if (state.InSync)
        {
            return new CheckResult(CheckStatus.Ok, IntegrationRemoteCheckName, $"{branch} equals {state.Remote}/{branch}");
        }

        var fix = state.Diverged || state.Behind > 0
            ? $"Merge {state.Remote}/{branch} into {branch} in a detached worktree (CONTRIBUTING.md, \"Integration and pool branches\"), then let the next pool merge push it. Never force-push the branch."
            : $"Run a pool merge, or 'git push {state.Remote} {branch}'; the pool pushes the branch after each task merge.";
        return new CheckResult(state.Diverged ? CheckStatus.Fail : CheckStatus.Warn, IntegrationRemoteCheckName, state.Message, fix);
    }

    /// <summary>Name of the doctor line about core.longpaths.</summary>
    public const string LongPathsCheckName = "git longpaths";

    /// <summary>The command that turns core.longpaths on for the project's repository.</summary>
    public const string LongPathsFix = "git config --local core.longpaths true";

    /// <summary>
    /// On Windows, reports whether core.longpaths reads as true for the repository (WARN when it is false or unset).
    /// On other platforms it is SKIP and the reader is never called. Only reads git config; never writes it.
    /// </summary>
    public static async Task<CheckResult> LongPathsCheckAsync(string? repoRoot, bool isWindows, Func<string, string, CancellationToken, Task<string?>> reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (!isWindows)
        {
            return new CheckResult(CheckStatus.Skip, LongPathsCheckName, "only needed on Windows");
        }

        if (repoRoot is null)
        {
            return new CheckResult(CheckStatus.Skip, LongPathsCheckName, "needs a git repository");
        }

        var value = (await reader(repoRoot, "core.longpaths", ct).ConfigureAwait(false))?.Trim();
        if (IsGitTrue(value))
        {
            return new CheckResult(CheckStatus.Ok, LongPathsCheckName, "core.longpaths is true");
        }

        var state = string.IsNullOrEmpty(value) ? "is not set" : $"is \"{value}\"";
        return new CheckResult(CheckStatus.Warn, LongPathsCheckName,
            $"core.longpaths {state}; git commands in deep worktrees may fail with \"Filename too long\"", LongPathsFix);
    }

    /// <summary>Reads a git config value with <c>git config --get</c> in the repository; null when it is unset or git fails.</summary>
    public static async Task<string?> ReadGitConfigAsync(string repoRoot, string key, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(repoRoot, ["config", "--get", key], ct).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    private static bool IsGitTrue(string? value) =>
        value is not null && (value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("on", StringComparison.OrdinalIgnoreCase)
            || value == "1");

    /// <summary>Name of the doctor line about the author of the agent's commits.</summary>
    public const string AgentIdentityCheckName = "agent identity";

    /// <summary>
    /// Warns when the agent's commits would still use the placeholder author and the project pushes somewhere: the
    /// repository has the configured remote, or the publisher is not the local one. The fix names the repository's
    /// own git author when it has one.
    /// </summary>
    public static async Task<CheckResult> AgentIdentityCheckAsync(string projectRoot, AutopilotConfig config,
        bool isRepoRoot, Func<string, string, CancellationToken, Task<string?>> readGitConfig, CancellationToken ct)
    {
        var identity = config.Identity is null ? GitIdentity.Default : new GitIdentity(config.Identity.Name, config.Identity.Email);
        if (!identity.IsPlaceholder)
        {
            return new CheckResult(CheckStatus.Ok, AgentIdentityCheckName, $"{identity.Name} <{identity.Email}>");
        }

        var remoteUrl = isRepoRoot ? await readGitConfig(projectRoot, $"remote.{config.Remote}.url", ct).ConfigureAwait(false) : null;
        var publishes = !string.IsNullOrWhiteSpace(remoteUrl)
            || !string.Equals(config.Modules.Publisher.Type, "local", StringComparison.OrdinalIgnoreCase);
        if (!publishes)
        {
            return new CheckResult(CheckStatus.Ok, AgentIdentityCheckName, $"{identity.Name} <{identity.Email}> (the placeholder; the project has no remote and no publisher)");
        }

        var name = isRepoRoot ? await readGitConfig(projectRoot, "user.name", ct).ConfigureAwait(false) : null;
        var email = isRepoRoot ? await readGitConfig(projectRoot, "user.email", ct).ConfigureAwait(false) : null;
        var offer = string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email)
            ? "Set identity.name and identity.email in .autopilot/autopilot.json (Settings, Agent, Agent identity) to the author your repository requires."
            : $"Set identity.name and identity.email in .autopilot/autopilot.json (Settings, Agent, Agent identity), for example to the repository's git author {name!.Trim()} <{email!.Trim()}>.";
        return new CheckResult(CheckStatus.Warn, AgentIdentityCheckName,
            $"agent commits are authored by the placeholder {identity.Name} <{identity.Email}>; the project has a remote or a publisher, so branches would be pushed under it",
            offer);
    }

    /// <summary>Shows the names a sample task would get from the configured or default templates.</summary>
    /// <summary>
    /// A warning (never a failure) when a repository file the agent will get asks to wait for a person: runs are unattended,
    /// so nobody answers. Null when no such file is given to the agent, or the setting is unreadable (the config check says so).
    /// </summary>
    public static CheckResult? RepoAssetsCheck(string projectRoot, AutopilotConfig config)
    {
        IReadOnlyList<Autopilot.Core.Knowledge.WaitForPersonWarning> found;
        try
        {
            found = Autopilot.Core.Knowledge.RepoAssetWarnings.Find(projectRoot, config.RepoAssets, config.RepoAssetFiles);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }

        return found.Count == 0
            ? null
            : new CheckResult(CheckStatus.Warn, "repository agent files",
                "these files ask the agent to wait for a person, and runs are unattended: " + string.Join("; ", found.Select(f => $"{f.Path} (\"{f.Phrase}\")")),
                "Take the file out of repoAssets or repoAssetFiles, or change its wording. The agent cannot ask anyone.");
    }

    /// <summary>
    /// A warning (never a failure) for a server of the <c>mcp</c> setting that the project's <c>.mcp.json</c> does not have, or that
    /// does not start (ADR 0174). Runs go on without such a server. Null when the setting lists no server; OK when all start.
    /// <paramref name="probe"/> returns why a server did not start, or null.
    /// </summary>
    public static async Task<CheckResult?> McpServersCheckAsync(string projectRoot, AutopilotConfig config, CancellationToken ct,
        Func<Autopilot.Core.McpServerSpec, string, CancellationToken, Task<McpProbeResult?>>? probe = null,
        Func<string, string?>? getEnvironment = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        var listed = (config.Mcp ?? []).Select(m => m.Server).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList();
        if (listed.Count == 0)
        {
            return null;
        }

        var found = Autopilot.Core.Scheduling.ScheduledPromptRunner.McpServersOf(projectRoot, listed);
        var problems = listed.Where(s => !found.ContainsKey(s)).Select(s => $"\"{s}\" is not in .mcp.json").ToList();
        var skipped = new List<string>();
        foreach (var (name, spec) in found)
        {
            var result = await (probe ?? ProbeMcpServerAsync)(spec, projectRoot, ct).ConfigureAwait(false);
            if (result is not null)
            {
                if (result.Skip)
                {
                    skipped.Add($"\"{name}\" was not probed: {result.Reason}");
                }
                else
                {
                    problems.Add($"\"{name}\" does not start: {result.Reason}");
                }
            }

            // ADR 0245: the env block is expanded from this process; a variable that is not set gives the server an empty value.
            foreach (var variable in (spec.Env ?? new Dictionary<string, string>()).Values
                .SelectMany(v => Autopilot.Core.Mcp.McpEnvironment.Unset(v, getEnvironment)).Distinct(StringComparer.Ordinal))
            {
                problems.Add($"\"{name}\" has an env entry that refers to {variable}, which is not set and has no default");
            }
        }

        if (problems.Count > 0)
        {
            return new CheckResult(CheckStatus.Warn, "MCP servers", string.Join("; ", problems.Concat(skipped)) + ". Runs go on without them.",
                "Add the server to .mcp.json or take it out of the mcp setting, and make sure its command runs on this computer.");
        }

        return skipped.Count > 0
            ? new CheckResult(CheckStatus.Skip, "MCP servers", string.Join("; ", skipped))
            : new CheckResult(CheckStatus.Ok, "MCP servers", $"{listed.Count} listed, all start");
    }

    /// <summary>What a probe found: a server that did not start (WARN) or one that cannot be probed the way a run starts it (SKIP).</summary>
    public sealed record McpProbeResult(string Reason, bool Skip);

    /// <summary>
    /// Finds the file a command name starts: a name with a folder is taken as it is; any other name is looked up in
    /// <paramref name="path"/>, on Windows with each of <paramref name="pathExt"/> added (so <c>npx</c> finds <c>npx.cmd</c>). Null when not found.
    /// </summary>
    public static string? ResolveMcpCommand(string command, string workingDirectory, string? path, string? pathExt, bool windows)
    {
        if (command.Contains('/', StringComparison.Ordinal) || command.Contains('\\', StringComparison.Ordinal))
        {
            return command;
        }

        var extensions = new List<string> { string.Empty };
        if (windows)
        {
            var listedExt = (string.IsNullOrWhiteSpace(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            extensions = Path.HasExtension(command) ? [string.Empty, .. listedExt] : [.. listedExt, string.Empty];
        }

        var folders = new List<string>();
        if (windows)
        {
            folders.Add(workingDirectory);
        }

        folders.AddRange((path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var folder in folders)
        {
            foreach (var ext in extensions)
            {
                try
                {
                    var candidate = Path.Combine(folder, command + ext);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // An invalid PATH entry.
                }
            }
        }

        return null;
    }

    /// <summary>Starts a stdio server in the repository folder and waits two seconds: one that has ended by then did not start.</summary>
    private static async Task<McpProbeResult?> ProbeMcpServerAsync(Autopilot.Core.McpServerSpec spec, string workingDirectory, CancellationToken ct)
    {
        var resolved = ResolveMcpCommand(spec.Command, workingDirectory, Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"), OperatingSystem.IsWindows());
        if (resolved is null)
        {
            return new McpProbeResult($"the command \"{spec.Command}\" was not found on PATH", Skip: true);
        }

        var info = new System.Diagnostics.ProcessStartInfo(resolved)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var arg in spec.Args)
        {
            info.ArgumentList.Add(arg);
        }

        foreach (var (variable, raw) in spec.Env ?? new Dictionary<string, string>())
        {
            info.Environment[variable] = Autopilot.Core.Mcp.McpEnvironment.Expand(raw, Environment.GetEnvironmentVariable);
        }

        System.Diagnostics.Process? process = null;
        try
        {
            process = System.Diagnostics.Process.Start(info);
            if (process is null)
            {
                return new McpProbeResult("the process could not be started", Skip: true);
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }

            return new McpProbeResult($"it ended at once with exit code {process.ExitCode}", Skip: false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new McpProbeResult(ex.Message, Skip: true);
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        // The kill is asynchronous: wait, so the repository folder is free when the probe returns.
                        process.WaitForExit(2000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already gone.
                }

                process.Dispose();
            }
        }
    }

    public static CheckResult NamingCheck(AutopilotConfig config)
    {
        var sample = new Autopilot.Core.WorkItem("42", "Add retry to the upload client", string.Empty, ["bug"]);
        var commit = Autopilot.Core.Git.NamingTemplates.Commit(config, sample, 1).Split('\n')[0];
        var prTitle = Autopilot.Core.Git.NamingTemplates.PullRequestTitleOverride(config, sample)
            ?? Autopilot.Core.Git.NamingTemplates.PullRequestTitle(config, sample);
        var detail = $"sample task 42: branch \"{Autopilot.Core.Git.NamingTemplates.TaskBranch(config, "42")}\", commit \"{commit}\", pull request title \"{prTitle}\"";
        var defaults = new List<string>();
        if (string.IsNullOrWhiteSpace(config.CommitTemplate)) { defaults.Add("commitTemplate"); }
        if (string.IsNullOrWhiteSpace(config.PrTitleTemplate)) { defaults.Add("prTitleTemplate"); }
        var previewOnly = Autopilot.Core.Git.NamingTemplates.BranchTemplateNotAppliedReason(config);
        if (previewOnly is not null) { detail += "; " + previewOnly; }
        // A default was not checked against the repository's history, so it must not read as "ok".
        if (defaults.Count > 0)
        {
            return new CheckResult(CheckStatus.Warn, "naming", $"{detail}; defaults, not checked against the repository: {string.Join(", ", defaults)}",
                "Set the templates to match your history (the add-project review page proposes them), or accept the defaults.");
        }

        return previewOnly is null
            ? new CheckResult(CheckStatus.Ok, "naming", detail)
            : new CheckResult(CheckStatus.Warn, "naming", detail, "Use a branchTemplate whose only placeholder is {id} (for example \"feat/{id}\"), or clear it and set branchPrefix.");
    }

    /// <summary>
    /// FAIL when <c>sandbox.runAs</c> is set but Credential Manager holds no <c>autopilot-sandbox/&lt;account&gt;</c> entry
    /// (or there is no Credential Manager on this platform). WARN when the setting is absent: the sandbox is off (<see cref="SandboxOffCheck"/>). Never shows the password.
    /// </summary>
    public static CheckResult? SandboxCheck(AutopilotConfig config, Autopilot.Core.Process.ICredentialStore store)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(config.Sandbox?.RunAs))
        {
            return SandboxOffCheck();
        }

        var account = config.Sandbox!.RunAs!;
        var target = Autopilot.Core.Process.SandboxCredential.TargetFor(account);
        if (store.UnavailableReason is { } unavailable)
        {
            return new CheckResult(CheckStatus.Fail, "sandbox",
                $"sandbox.runAs is \"{account}\", which needs the credential \"{target}\", but {unavailable}",
                "Remove sandbox.runAs on this machine, or run the gate on Windows.");
        }

        return string.IsNullOrEmpty(store.Read(target))
            ? new CheckResult(CheckStatus.Fail, "sandbox",
                $"sandbox.runAs is \"{account}\" but Windows Credential Manager has no credential \"{target}\"",
                $"Store the account's password: cmdkey /generic:{target} /user:{account} /pass:<password>")
            : new CheckResult(CheckStatus.Ok, "sandbox", $"build and test run as \"{account}\" (credential \"{target}\" found)");
    }

    private static async Task<CheckResult> ContextCheckAsync(string projectRoot, AutopilotConfig config, GitClient? git, ResolvedBranch? baseBranch, CancellationToken ct)
    {
        const string Name = "context";
        if (config.Context.Count == 0)
        {
            return new CheckResult(CheckStatus.Skip, Name, "none; list project rule files in \"context\" (for example \"docs/agent-rules.md\") to give them to every agent");
        }

        if (git is null || baseBranch is null)
        {
            return new CheckResult(CheckStatus.Skip, Name, "needs the base branch; context is read from the base commit");
        }

        var context = await ProjectContext.LoadAsync(git, baseBranch.Commit, config.Context, ct).ConfigureAwait(false);
        if (context.Missing.Count > 0)
        {
            var onlyHere = context.Missing.Where(p => File.Exists(Path.Combine(projectRoot, p)) || Directory.Exists(Path.Combine(projectRoot, p))).ToList();
            var fix = onlyHere.Count > 0
                ? $"Commit {string.Join(", ", onlyHere)} to {config.BaseBranch}: context is read from the base commit, not the working tree."
                : "Fix the paths in \"context\" in .autopilot/autopilot.json, or commit the files to the base branch.";
            return new CheckResult(CheckStatus.Fail, Name, $"not in the base commit {Short(baseBranch.Commit)}: {string.Join(", ", context.Missing)}", fix);
        }

        var detail = $"{context.Files.Count} file(s), {context.TotalChars} characters from {Short(baseBranch.Commit)}; the agent cannot write them";
        return context.Notes.Count == 0
            ? new CheckResult(CheckStatus.Ok, Name, detail)
            : new CheckResult(CheckStatus.Warn, Name, detail + Environment.NewLine + string.Join(Environment.NewLine, context.Notes.Select(n => "        " + n)),
                $"Keep the context under {ProjectContext.MaxChars} characters in total, or list fewer files.");
    }

    private static async Task<IReadOnlyList<CheckResult>> BuildAndTestChecksAsync(
        string projectRoot, AutopilotConfig? config, GitClient? git, ResolvedBranch? baseBranch, BaseResolution? resolution, DoctorOptions options, TextWriter output, CancellationToken ct)
    {
        var interval = options.ProgressInterval is { } p && p > TimeSpan.Zero ? p : TimeSpan.FromSeconds(30);
        if (options.SkipBuild)
        {
            return [new(CheckStatus.Skip, "build command", "--skip-build"), new(CheckStatus.Skip, "test command", "--skip-build")];
        }

        if (config is null)
        {
            return [new(CheckStatus.Skip, "build command", "needs a valid config"), new(CheckStatus.Skip, "test command", "needs a valid config")];
        }

        var logFolder = Path.Combine(ProjectPaths.OutFolder(projectRoot, options.DataFolder), "doctor");
        Directory.CreateDirectory(logFolder);
        var buildLog = Path.Combine(logFolder, "build.log");
        var testLog = Path.Combine(logFolder, "test.log");
        DeleteIfExists(buildLog);
        DeleteIfExists(testLog);

        ProcessResult build;
        ProcessResult? test;
        TrxCounts counts;
        string where;
        if (options.InPlace)
        {
            where = "in the project folder";
            if (!string.IsNullOrWhiteSpace(config.Commands.Setup))
            {
                await output.WriteLineAsync("running setup in the project folder ...").ConfigureAwait(false);
                var inPlaceSetup = await SetupStep.RunAsync(config.Commands.Setup, projectRoot, ProjectPaths.SetupCacheFolder(projectRoot, options.DataFolder),
                    BuildTimeout, GateFactsCollector.CommandEnvironment, config.PassEnvironment, ct).ConfigureAwait(false);
                if (!inPlaceSetup.Ok)
                {
                    return await SetupFailedAsync(config, inPlaceSetup.Result!, where, logFolder, ct).ConfigureAwait(false);
                }
            }

            await output.WriteLineAsync("running build in the project folder (can take minutes; use --skip-build to skip) ...").ConfigureAwait(false);
            build = await WithProgressAsync(output, interval, "running build",
                () => ShellRunner.RunAsync(config.Commands.Build, projectRoot, BuildTimeout, GateFactsCollector.CommandEnvironment, ct, config.PassEnvironment), ct).ConfigureAwait(false);
            if (build.Succeeded)
            {
                await output.WriteLineAsync("running tests in the project folder ...").ConfigureAwait(false);
                test = await WithProgressAsync(output, interval, "running tests",
                    () => ShellRunner.RunAsync(config.Commands.Test, projectRoot, BuildTimeout, GateFactsCollector.CommandEnvironment, ct, config.PassEnvironment), ct).ConfigureAwait(false);
            }
            else
            {
                test = null;
            }
            counts = TrxCounts.None;
        }
        else
        {
            if (git is null || baseBranch is null)
            {
                const string Reason = "needs the base branch for a clean checkout; fix it, or run 'autopilot doctor --in-place'";
                return [new(CheckStatus.Skip, "build command", Reason), new(CheckStatus.Skip, "test command", Reason)];
            }

            where = $"on a clean checkout of {(resolution?.UsesOrigin == true ? config.Remote + "/" : string.Empty)}{config.BaseBranch} ({Short(baseBranch.Commit)}), like the gate";
            var worktreeRoot = options.WorktreeRoot ?? GitClient.DefaultWorktreeRoot(projectRoot);
            var collector = new GateFactsCollector(git, config, worktreeRoot)
            {
                CommandTimeoutOverride = BuildTimeout,
                SetupCacheFolder = ProjectPaths.SetupCacheFolder(projectRoot, options.DataFolder),
            };
            await output.WriteLineAsync("running build and tests on a clean checkout (can take minutes; use --skip-build to skip) ...").ConfigureAwait(false);
            var run = await WithProgressAsync(output, interval, "running build and tests",
                () => collector.BuildAndTestCommitAsync(CheckoutName, "check", baseBranch.Commit, new StringBuilder(), ct), ct).ConfigureAwait(false);
            if (run.SetupFailed)
            {
                return await SetupFailedAsync(config, run.Build!, where, logFolder, ct).ConfigureAwait(false);
            }

            build = run.Build!;
            test = run.Test;
            counts = run.Counts;
        }

        // On a local base that is behind origin, the old code is the first suspect of a failure.
        var stale = !options.InPlace && resolution is { StaleLocal: true } ? resolution : null;
        string Cause(string detail) => stale is null ? detail : $"Likely cause: {stale.Note}; the check ran on that old code.{Environment.NewLine}        {detail}";
        string StaleFix(string fix) => stale is null ? fix : $"Push the local commits or merge {config.Remote}/{config.BaseBranch} into {config.BaseBranch} first, then run the checks again. Otherwise: {fix}";

        var checks = new List<CheckResult>();
        await File.WriteAllTextAsync(buildLog, build.Output, ct).ConfigureAwait(false);
        checks.Add(build.Succeeded
            ? new CheckResult(CheckStatus.Ok, "build command", $"{config.Commands.Build} ({build.Duration.TotalSeconds:0}s, {where})")
            : new CheckResult(CheckStatus.Fail, "build command", Cause(FailureDetail(config.Commands.Build, build, where, buildLog)),
                StaleFix("Make the build pass on the base branch, or fix commands.build.")));

        if (test is null)
        {
            checks.Add(new CheckResult(CheckStatus.Skip, "test command", "the build failed"));
            return checks;
        }

        await File.WriteAllTextAsync(testLog, test.Output, ct).ConfigureAwait(false);
        string countText;
        int? total;
        var emptyRun = false;
        if (counts.Found)
        {
            countText = $", {counts.Total} .NET test{(counts.Total == 1 ? string.Empty : "s")} counted (only .NET TRX results are counted), {counts.Skipped} skipped";
            total = counts.Total;
        }
        else
        {
            var summary = TestSummaryParser.Parse(test.Output);
            emptyRun = summary.EmptyRun;
            countText = summary.EmptyRun ? ", nothing to test" : summary.Found ? $", {summary.Total} tests, {summary.Skipped} skipped" : ", no test summary found";
            total = summary.Found ? summary.Total : null;
        }

        // A test command that runs no test passes just like a green one, so it is a warning, not a pass.
        var passedDetail = $"{config.Commands.Test} ({test.Duration.TotalSeconds:0}s{countText}, {where})";
        checks.Add(!test.Succeeded
            ? new CheckResult(CheckStatus.Fail, "test command", Cause(FailureDetail(config.Commands.Test, test, where, testLog)),
                StaleFix("Make the tests pass on the base branch, or fix commands.test."))
            : !emptyRun && total is null or 0
                ? new CheckResult(CheckStatus.Warn, "test command", passedDetail + (total is 0 ? "; it ran no test" : "; nothing in the output says how many tests ran"),
                    $"Check that the test command finds the tests (full log: {testLog}). A command that runs no test passes like a green one.")
                : new CheckResult(CheckStatus.Ok, "test command", passedDetail));
        return checks;
    }

    /// <summary>A failing setup stops the check: build and test are not run, and the message names the setup command and its output.</summary>
    private static async Task<IReadOnlyList<CheckResult>> SetupFailedAsync(AutopilotConfig config, ProcessResult setup, string where, string logFolder, CancellationToken ct)
    {
        var setupLog = Path.Combine(logFolder, "setup.log");
        await File.WriteAllTextAsync(setupLog, setup.Output, ct).ConfigureAwait(false);
        const string Skipped = "the setup command failed";
        return
        [
            new CheckResult(CheckStatus.Fail, "setup command", FailureDetail(config.Commands.Setup!, setup, where, setupLog),
                "Fix commands.setup so it prepares a clean checkout (install the dependencies), or remove it."),
            new CheckResult(CheckStatus.Skip, "build command", Skipped),
            new CheckResult(CheckStatus.Skip, "test command", Skipped),
        ];
    }

    private static string FailureDetail(string command, ProcessResult result, string where, string logFile)
    {
        var text = new StringBuilder($"{command} {Failure(result)} {where}");
        foreach (var line in RelevantLines(result.Output))
        {
            text.Append(Environment.NewLine).Append("        | ").Append(line);
        }

        foreach (var line in Autopilot.Core.Analysis.FailureExplainer.Explain(command, result.ExitCode, result.Output))
        {
            text.Append(Environment.NewLine).Append("        > ").Append(line);
        }

        text.Append(Environment.NewLine).Append("        Full log: ").Append(logFile);
        return text.ToString();
    }

    /// <summary>A tool of the stack: installed, and inside the version range the repository asks for.</summary>
    private static async Task<CheckResult> ToolCheckAsync(ToolRequirement tool, string workingDirectory, CancellationToken ct)
    {
        var installed = await ToolCheckAsync(tool.Name, tool.VersionCommand, tool.Fix, workingDirectory, ct).ConfigureAwait(false);
        return installed.Status == CheckStatus.Ok ? WithRange(installed, tool) : installed;
    }

    /// <summary>An installed tool's line, compared with the version range the repository asks for. A mismatch is a warning.</summary>
    public static CheckResult WithRange(CheckResult installed, ToolRequirement tool)
    {
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(tool);
        if (tool.Range is null)
        {
            return installed;
        }

        return StackProfile.Satisfies(installed.Detail, tool.Range) switch
        {
            true => installed with { Detail = $"{installed.Detail} (required {tool.Range}, {tool.Evidence})" },
            false => new CheckResult(CheckStatus.Warn, tool.Name, $"{installed.Detail} is installed, but the repository requires {tool.Range} ({tool.Evidence}); the install and the build may fail with an unrelated error", tool.Fix),
            null => installed with { Detail = $"{installed.Detail} (the required range '{tool.Range}' could not be read, {tool.Evidence})" },
        };
    }

    /// <summary>
    /// Warns when the gate asks for a test change but no file in the repository matches the test file patterns:
    /// then every source change would be rejected.
    /// </summary>
    public static CheckResult? TestFilesCheck(AutopilotConfig config, StackFacts facts)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(facts);
        if (!config.Gate.RequireTestChange || facts.Stacks.Count == 0)
        {
            return null;
        }

        var count = facts.CountMatching(config.Gate.TestPaths);
        return count > 0
            ? new CheckResult(CheckStatus.Ok, "test files", $"{count} file(s) match the test file patterns ({string.Join(", ", config.Gate.TestPaths)})")
            : new CheckResult(CheckStatus.Warn, "test files", $"no file matches the test file patterns ({string.Join(", ", config.Gate.TestPaths)}), so a source change can never come with a test change",
                "Set gate.testPaths in .autopilot/autopilot.json to the patterns of your test files (for example **/*.test.ts), or turn off gate.requireTestChange.");
    }

    /// <summary>
    /// Warns when the implementer may run none of the commands the stack needs (for example only dotnet commands in a
    /// Node repository). The configured build and test command lines are always allowed on top of the list.
    /// </summary>
    public static CheckResult? AgentCommandsCheck(AutopilotConfig config, StackFacts facts)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(facts);
        var allowed = config.Roles.Implementer.AllowedCommands;
        var needed = facts.AgentCommands.Select(c => c.Value).Where(c => !StackProfile.GitCommands.Contains(c)).ToList();
        if (facts.Stacks.Count == 0 || needed.Count == 0)
        {
            return null;
        }

        var missing = needed.Where(n => !allowed.Contains(n, StringComparer.Ordinal)).ToList();
        if (missing.Count < needed.Count)
        {
            return new CheckResult(CheckStatus.Ok, "agent commands", string.Join(", ", allowed));
        }

        var kinds = string.Join(" and ", facts.Stacks.Select(s => s.Kind).Distinct());
        return new CheckResult(CheckStatus.Warn, "agent commands",
            $"the implementer may run none of the commands this {kinds} project needs (allowed: {(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}); only the exact build and test command lines would run",
            $"Add them to roles.implementer.allowedCommands in .autopilot/autopilot.json, for example: {string.Join(", ", missing.Take(6))}.");
    }

    /// <summary>One line for one Claude Code sign-in: signed in or not, by a real call in that sign-in's config folder.</summary>
    public static async Task<CheckResult> SignInCheckAsync(
        ClaudeSignIn signIn, Func<ClaudeSignIn, CancellationToken, Task<Autopilot.ClaudeCode.ClaudeAuthStatus>>? checker, CancellationToken ct)
    {
        var name = $"claude sign-in {signIn.Name}";
        var status = checker is not null
            ? await checker(signIn, ct).ConfigureAwait(false)
            : await Autopilot.ClaudeCode.ClaudeAuth.StatusAsync("claude", ct, configFolder: signIn.ConfigFolder).ConfigureAwait(false);
        var where = signIn.ConfigFolder ?? "default config folder";
        if (status.LoggedIn)
        {
            return new CheckResult(CheckStatus.Ok, name, $"signed in{(status.Email is { } email ? " as " + email : string.Empty)} ({where})");
        }

        var fix = signIn.ConfigFolder is null
            ? "Run 'claude auth login'."
            : $"Sign in with CLAUDE_CONFIG_DIR set to {signIn.ConfigFolder}: claude auth login.";
        return new CheckResult(CheckStatus.Fail, name, $"not signed in ({where}): {status.Problem}", fix);
    }

    private static async Task<CheckResult> ToolCheckAsync(string name, string command, string fix, string workingDirectory, CancellationToken ct)
    {
        var result = await ShellRunner.RunAsync(command, workingDirectory, VersionTimeout, null, ct).ConfigureAwait(false);
        var firstLine = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return result.Succeeded
            ? new CheckResult(CheckStatus.Ok, name, firstLine ?? "installed")
            : new CheckResult(CheckStatus.Fail, name, $"'{command}' did not run", fix);
    }

    private static async Task<CheckResult> WorkItemsCheckAsync(string projectRoot, string type, CancellationToken ct, string? dataFolder = null)
    {
        if (!string.Equals(type, "local", StringComparison.OrdinalIgnoreCase))
        {
            return new CheckResult(CheckStatus.Fail, "work items", $"module \"{type}\" is not built yet", "Use \"local\" for modules.workItems.type for now.");
        }

        var source = new LocalWorkItemSource(projectRoot, dataFolder);
        if (!Directory.Exists(source.TasksFolder))
        {
            return new CheckResult(CheckStatus.Fail, "work items", $"{source.TasksFolder} does not exist", "Run 'autopilot init' or create the folder and add a task file.");
        }

        var open = await source.ListOpenAsync(ct).ConfigureAwait(false);
        return new CheckResult(CheckStatus.Ok, "work items", $"local, {open.Count} open task(s) in .autopilot/tasks");
    }

    /// <summary>A warning when the work items come from elsewhere but open local task files exist; null otherwise.</summary>
    public static async Task<CheckResult?> LocalTasksCheckAsync(string projectRoot, string type, CancellationToken ct, string? dataFolder = null)
    {
        var open = await new LocalWorkItemSource(projectRoot, dataFolder).ListOpenAsync(ct).ConfigureAwait(false);
        return open.Count == 0
            ? null
            : new CheckResult(CheckStatus.Warn, "local tasks", $"{open.Count} local task files are not read while workItems is {type}",
                "To work on them for one run, add --source local to triage, implement or run. Otherwise mark them 'Status: done' or remove them.");
    }

    private static async Task<IReadOnlyList<CheckResult>> AzureDevOpsChecksAsync(string projectRoot, AutopilotConfig config, bool forItems, bool forPublisher, CancellationToken ct)
    {
        const string Name = "azure devops";
        var module = forPublisher ? config.Modules.Publisher : config.Modules.WorkItems;
        try
        {
            using var ado = AzureDevOpsModule.Create(module, projectRoot, config.BaseBranch, Autopilot.Core.Git.NamingTemplates.TaskBranchPrefix(config), requireRepository: forPublisher, projectRemote: config.Remote,
                otherTargetBranches: TargetBranches(config));
            var results = new List<CheckResult>();
            if (ado.Settings.Auth == AzureDevOpsAuth.AzureCli)
            {
                results.Add(new CheckResult(CheckStatus.Ok, $"{Name}: Azure CLI config folder", ado.Settings.AzureConfigDirDescription));
            }

            if (forItems)
            {
                // The work item source reads its own block; recordTriage lives there.
                var itemSettings = AzureDevOpsSettings.FromModule(config.Modules.WorkItems, requireRepository: false, projectRemote: config.Remote, projectRoot: projectRoot);
                results.Add(new CheckResult(CheckStatus.Ok, $"{Name}: triage results", itemSettings.RecordTriageDescription));
                results.Add(new CheckResult(CheckStatus.Ok, $"{Name}: done states", itemSettings.DoneStatesDescription));
                if (config.Sync.WriteBack.States.Any && itemSettings.StateMap.Count > 0)
                {
                    results.Add(new CheckResult(CheckStatus.Warn, $"{Name}: state map",
                        "modules.workItems.settings.stateMap and sync.writeBack.states are both set; sync.writeBack.states wins for the events it covers, and stateMap still moves the item at its own events (for example draft-pr).",
                        "Remove stateMap, or make it agree with sync.writeBack.states (docs/SYNC.md, ADR 0135)."));
                }
            }

            var checks = await ado.Doctor.RunAsync(ct).ConfigureAwait(false);
            results.AddRange(checks.Select(c => new CheckResult(
                c.Status switch
                {
                    AzureDevOpsCheckStatus.Ok => CheckStatus.Ok,
                    AzureDevOpsCheckStatus.Fail => CheckStatus.Fail,
                    AzureDevOpsCheckStatus.Warn => CheckStatus.Warn,
                    _ => CheckStatus.Skip,
                },
                $"{Name}: {c.Name}",
                c.Detail,
                c.Fix)));

            // Work item access is checked by the connection checker (the write check saves nothing).
            if (checks.Where(c => c.Name is "Azure DevOps token" or "Azure DevOps project").All(c => c.Status == AzureDevOpsCheckStatus.Ok))
            {
                foreach (var access in new[] { await ado.Checks.CheckWorkItemReadAsync(ct).ConfigureAwait(false), await ado.Checks.CheckWorkItemWriteAsync(ct).ConfigureAwait(false) })
                {
                    results.Add(new CheckResult(
                        access.Outcome switch
                        {
                            CheckOutcome.Ok => CheckStatus.Ok,
                            CheckOutcome.Warn => CheckStatus.Warn,
                            CheckOutcome.Fail => CheckStatus.Fail,
                            _ => CheckStatus.Skip,
                        },
                        $"{Name}: {access.Title.ToLowerInvariant()}",
                        access.Message,
                        access.Fix));
                }
            }

            return results;
        }
        catch (AzureDevOpsSettingsException ex)
        {
            return [new CheckResult(CheckStatus.Fail, Name, ex.Message, "Fix the module settings in .autopilot/autopilot.json; docs/AZURE-DEVOPS.md lists them.")];
        }
    }

    /// <summary>
    /// The branches pull requests are opened into besides <c>baseBranch</c>: the branch of each release that is not shipped, and the
    /// final pull request target of the integration branch.
    /// </summary>
    public static IReadOnlyList<string> TargetBranches(AutopilotConfig config)
    {
        var branches = new List<string>();
        branches.AddRange(config.Releases.Items.Where(r => r.State != ReleaseStates.Shipped).Select(r => r.Branch));
        if (config.Pool.Integration.Enabled && !string.IsNullOrWhiteSpace(config.Pool.Integration.BaseBranch))
        {
            branches.Add(config.Pool.Integration.BaseBranch!);
        }

        return [.. branches.Where(b => !string.IsNullOrWhiteSpace(b)).Distinct(StringComparer.Ordinal)];
    }

    private static CheckResult PublisherCheck(string type) =>
        string.Equals(type, "local", StringComparison.OrdinalIgnoreCase)
            ? new CheckResult(CheckStatus.Ok, "publisher", "local, drafts go to .autopilot/out/runs/<id>/")
            : new CheckResult(CheckStatus.Fail, "publisher", $"module \"{type}\" is not built yet", "Use \"local\" for modules.publisher.type for now.");

    /// <summary>Reads the diagnostics source once: how many events, over which time range, how many bad lines.</summary>
    public static async Task<CheckResult> DiagnosticsCheckAsync(string projectRoot, ModuleConfig module, CancellationToken ct)
    {
        const string Name = "diagnostics";
        const string SettingFix = "Set modules.diagnostics.settings.path in .autopilot/autopilot.json to a JSON Lines file inside the project, or set modules.diagnostics.type to \"none\".";
        JsonlDiagnosticsSource? source;
        try
        {
            source = DiagnosticsSourceFactory.Create(projectRoot, module);
        }
        catch (DiagnosticsConfigException ex)
        {
            return new CheckResult(CheckStatus.Fail, Name, ex.Message, SettingFix);
        }

        if (source is null)
        {
            return new CheckResult(CheckStatus.Skip, Name, "off");
        }

        JsonlReadResult read;
        try
        {
            read = await source.ReadAllAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CheckResult(CheckStatus.Fail, Name, $"cannot read {source.FilePath}: {ex.Message}",
                "Create the file (one JSON object per line with timestamp, level, message, exception, route, statusCode, durationMs), or fix modules.diagnostics.settings.path.");
        }

        var skipped = read.SkippedLines == 0 ? string.Empty : $", {read.SkippedLines} unreadable line(s) skipped";
        if (read.Events.Count == 0)
        {
            return new CheckResult(CheckStatus.Fail, Name, $"no readable events in {source.FilePath}{skipped}",
                "Each line must be a JSON object with at least a \"timestamp\" (ISO 8601). Check the file, or fix modules.diagnostics.settings.path.");
        }

        var from = read.Events.Min(e => e.Timestamp).ToString("u", System.Globalization.CultureInfo.InvariantCulture);
        var to = read.Events.Max(e => e.Timestamp).ToString("u", System.Globalization.CultureInfo.InvariantCulture);
        return new CheckResult(CheckStatus.Ok, Name, $"jsonl, {read.Events.Count} event(s) from {from} to {to}{skipped} in {source.FilePath}");
    }

    private static string Failure(ProcessResult result) =>
        result.TimedOut ? "timed out" : $"failed with exit code {result.ExitCode}";

    private static string Short(string commit) => commit[..Math.Min(12, commit.Length)];

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>True when the part of a glob before its first wildcard exists, or there is no such part.</summary>
    private static bool LiteralPrefixExists(string projectRoot, string pattern)
    {
        var normalized = pattern.Replace('\\', '/');
        var wildcard = normalized.IndexOfAny(['*', '?', '[', '{']);
        string literal;
        if (wildcard < 0)
        {
            literal = normalized.TrimEnd('/');
        }
        else
        {
            var beforeWildcard = normalized[..wildcard];
            var slash = beforeWildcard.LastIndexOf('/');
            literal = slash <= 0 ? string.Empty : beforeWildcard[..slash];
        }

        if (literal.Length == 0)
        {
            return true;
        }

        var path = Path.Combine(projectRoot, literal);
        return Directory.Exists(path) || File.Exists(path);
    }

    private static bool SamePath(string a, string b) => Autopilot.Core.Paths.SamePathComparer.Same(a, b);
}
