using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Diagnostics;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Investigate;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    private async Task<AgentRunResult> RunAgentAsync(
        string id, AgentRole role, string workingDirectory, string prompt, IReadOnlyList<string> writablePaths, CancellationToken ct,
        string? recordAs = null, int? round = null, Func<Task<string?>>? postCheck = null, string? session = null, IReadOnlyList<WorkItemImage>? images = null,
        int? slice = null)
    {
        var runFolder = ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder);
        if (session is null || _config.Pool.Retry is not { Continue: true, ResumeSession: true } || !options.Runner.Capabilities.HasFlag(AgentCapabilities.Resume))
        {
            return await RunAgentOnceAsync(id, role, workingDirectory, prompt, writablePaths, ct, recordAs, round, postCheck, null, false, images, slice: slice).ConfigureAwait(false);
        }

        // The id is stored before the agent starts, so it is known however the run ends.
        var pending = (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false))?.Session;
        var resume = pending?.Step == session;
        var sessionId = resume ? pending!.Id : Guid.NewGuid().ToString();
        // A resumed session keeps the sign-in that started it (its files are in that sign-in's config folder); a session written before sign-ins existed ran on the default one. A new session takes the next sign-in in turn (ADR 0074).
        var signIn = options.SignIns is null ? null : resume ? pending!.SignIn ?? Workspace.ClaudeSignIn.DefaultName : options.SignIns.Next().Name;
        await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = new AgentSession(session, sessionId, signIn) }, ct).ConfigureAwait(false);
        if (resume)
        {
            Write($"{id}: resuming the interrupted {role.ToString().ToLowerInvariant()} session");
        }

        var result = await RunAgentOnceAsync(id, role, workingDirectory, resume ? PromptLibrary.ResumedPrompt(prompt) : prompt,
            writablePaths, ct, recordAs, round, postCheck, sessionId, resume, images, slice: slice, signIn: signIn).ConfigureAwait(false);

        // A conversation that cannot be resumed (never written, deleted) fails before its first turn: start a new one.
        // A usage limit or a lost sign-in fails that way too; with no other sign-in to take the run the conversation is kept
        // for later, otherwise (ADR 0074) the run starts a new session on another sign-in at once, as the old one cannot be read there.
        // A timeout also reports 0 turns, but the session was resumed and worked: a second run now would only take the time again.
        var accountProblem = resume && !result.Succeeded && Evals.InfrastructureErrors.IsAccountProblem(Evals.InfrastructureErrors.ClassifyRun(result));
        var otherSignIn = accountProblem && options.SignIns is { HasConfigured: true } rotation && rotation.AnyAvailable();
        if (resume && !result.Succeeded && !Pool.AgentTimeout.IsTimeout(result.Error)
            && (otherSignIn || (result.Turns == 0 && Evals.InfrastructureErrors.ClassifyRun(result) is null)))
        {
            Write(otherSignIn
                ? $"{id}: the sign-in \"{signIn}\" cannot run the session now, starting a new session on another sign-in: {result.Error}"
                : $"{id}: the session could not be resumed, starting a new one: {result.Error}");
            sessionId = Guid.NewGuid().ToString();
            signIn = options.SignIns?.Next().Name;
            await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = new AgentSession(session, sessionId, signIn) }, ct).ConfigureAwait(false);
            result = await RunAgentOnceAsync(id, role, workingDirectory, prompt, writablePaths, ct, recordAs, round, postCheck, sessionId, false, images, slice: slice, signIn: signIn).ConfigureAwait(false);
        }

        if (result.Succeeded)
        {
            await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = null }, ct).ConfigureAwait(false);
        }
        else if (options.SignIns is not null && result.SignIn is { } ranOn && ranOn != signIn)
        {
            // The runner moved a new session to another sign-in after a limit or a lost login: a later resume must look there.
            await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = new AgentSession(session, sessionId, ranOn) }, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>What a run of a role changes: the second opinion reuses the reviewer's role but has its own model, prompt, schema and read-only tools.</summary>
    private sealed record AgentOverrides(string Name, string Model, string SystemPrompt, string OutputSchema, RoleConfig RoleConfig);

    private static RoleConfig WithCommands(RoleConfig roleConfig, IEnumerable<string> commands) =>
        roleConfig with { AllowedCommands = roleConfig.AllowedCommands.Concat(commands).Distinct(StringComparer.Ordinal).ToList() };

    /// <summary>The full list of commands the implementer may run, built the same way for its run and for triage.</summary>
    private IReadOnlyList<string> ImplementerCommands() =>
        WithRoleCommands(AgentRole.Implementer, _config.Roles.For(AgentRole.Implementer)).AllowedCommands;

    /// <summary>The one place that adds the commands a role gets on top of its settings: read-only git when it has the shell, the
    /// project's setup, build and test commands for the implementer, red test and reviewer, and the ADR number commands for the implementer.</summary>
    private RoleConfig WithRoleCommands(AgentRole role, RoleConfig roleConfig)
    {
        var hasBash = roleConfig.AllowedTools.Contains("Bash", StringComparer.Ordinal);
        if (hasBash)
        {
            roleConfig = WithCommands(roleConfig, Policy.ToolPolicyEvaluator.ReadOnlyGitCommands);
        }

        if (role is AgentRole.Implementer or AgentRole.RedTest or AgentRole.Reviewer)
        {
            roleConfig = WithCommands(roleConfig, ConfiguredCommands(_config));
        }

        if (hasBash && role == AgentRole.Implementer && options.AdrNumbers is { } numbers)
        {
            roleConfig = WithCommands(roleConfig, numbers.Commands);
        }

        return roleConfig;
    }

    private async Task<AgentRunResult> RunAgentOnceAsync(
        string id, AgentRole role, string workingDirectory, string prompt, IReadOnlyList<string> writablePaths, CancellationToken ct,
        string? recordAs, int? round, Func<Task<string?>>? postCheck, string? sessionId, bool resumeSession, IReadOnlyList<WorkItemImage>? images,
        AgentOverrides? overrides = null, int? slice = null, string? signIn = null)
    {
        var runFolder = ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder);
        var number = NextRunNumber(runFolder);
        var roleName = overrides?.Name ?? role.ToString().ToLowerInvariant();
        var runDirectory = Path.Combine(runFolder, $"{number}-{roleName}");
        Directory.CreateDirectory(runDirectory);

        var roleConfig = overrides?.RoleConfig ?? _config.Roles.For(role);
        IReadOnlyDictionary<string, McpServerSpec>? mcpServers = null;
        if (overrides is null && options.DiagnosticsServer is { } diagnostics && DiagnosticsMcp.RoleUsesDiagnostics(role))
        {
            roleConfig = DiagnosticsMcp.WithDiagnosticsTools(roleConfig);
            mcpServers = new Dictionary<string, McpServerSpec> { [DiagnosticsMcp.ServerName] = diagnostics };
        }

        // What a listed project server is told about this run (ADR 0282). Built-in servers never get it.
        Mcp.McpRunContext? mcpContext = null;
        if (overrides is null && Mcp.ProjectMcpAccess.StepOf(role) is { } contextStep)
        {
            mcpContext = new Mcp.McpRunContext(id, await TitleAsync(id, ct).ConfigureAwait(false), contextStep, Path.GetFileName(runDirectory), options.ProjectKey ?? options.AdrNumbers?.ProjectKey);
        }

        // The investigation has no write tool; it gets the project's allowed MCP tools and nothing else outside the repository (ADR 0133).
        if (overrides is null && role == AgentRole.Investigate)
        {
            var access = InvestigateAccess.Resolve(_config.Investigate, _projectRoot, _config.Mcp, options.DataFolder);
            roleConfig = access.Role(roleConfig, _config.Investigate);
            mcpServers = access.Servers.Count == 0 ? null : mcpContext!.ApplyTo(access.Servers);
        }

        // The project's own MCP servers (ADR 0174): only the tools listed for this step, in this run's own mcp config. The same
        // code serves the pool, "Implement now" and the CLI, so no entry point differs. The investigation took its share above.
        if (overrides is null && role != AgentRole.Investigate && Mcp.ProjectMcpAccess.StepOf(role) is { } mcpStep)
        {
            var project = Mcp.ProjectMcpAccess.Resolve(_config.Mcp, mcpStep, _projectRoot, dataFolder: options.DataFolder).WithContext(mcpContext!);
            if (!project.IsEmpty)
            {
                roleConfig = project.AddTo(roleConfig);
                mcpServers = project.MergeInto(mcpServers);
                project.Write(runDirectory, mcpStep);
                foreach (var name in project.Missing)
                {
                    Write($"{id}: {project.WhyMissing(name)}; the {roleName} run goes on without it");
                }
            }
        }
        else if (overrides is null && role == AgentRole.Investigate)
        {
            var investigate = Mcp.ProjectMcpAccess.Resolve(_config.Mcp, "investigate", _projectRoot, _config.Investigate.Mcp, options.DataFolder).WithContext(mcpContext!);
            investigate.Write(runDirectory, "investigate");
            foreach (var name in investigate.Problems?.Keys ?? [])
            {
                Write($"{id}: {investigate.WhyMissing(name)}; the {roleName} run goes on without it");
            }
        }

        IReadOnlyList<string>? configuredCommands = null;
        if (overrides is null)
        {
            roleConfig = WithRoleCommands(role, roleConfig);
            if (role is AgentRole.Implementer or AgentRole.RedTest or AgentRole.Reviewer)
            {
                configuredCommands = ConfiguredCommands(_config);
            }
        }

        var writesCode = overrides is null && role is AgentRole.Implementer or AgentRole.RedTest;
        var gateOnly = overrides is null && _config.Commands is { FullTestsInGateOnly: true }
            && role is AgentRole.Implementer or AgentRole.RedTest or AgentRole.Reviewer;
        if (writesCode && File.Exists(Path.Combine(runFolder, TimeoutReport.TestLoopFileName)))
        {
            prompt = $"{prompt.TrimEnd()}\n\n{PromptLibrary.FilteredTestsNote}\n";
        }

        // The implementer gets its ADR and decision numbers from the workspace counter, never by guessing (ADR 0064).
        AgentEnvironment? environment = null;
        if (overrides is null && role == AgentRole.Implementer && options.AdrNumbers is { } numbers && roleConfig.AllowedTools.Contains("Bash", StringComparer.Ordinal))
        {
            environment = numbers.Environment;
            prompt += numbers.PromptNote;
        }

        // Triage and the implementer may read the related projects (their prompts name the folders); the reviewer and the rest never do.
        IReadOnlyList<string>? readOnlyFolders = null;
        if (overrides is null && role is AgentRole.Triage or AgentRole.Implementer && options.PrepareRelated is { } prepareRelated)
        {
            // Fetched and moved once per pipeline: a run of several steps does not fetch before each one.
            var related = _relatedRepositories ??= await prepareRelated(line => Write($"{id}: {line}"), ct).ConfigureAwait(false);
            if (related.Count > 0)
            {
                readOnlyFolders = related.Select(r => r.Folder).ToList();
                prompt += RelatedRepositories.Section(related);
            }
        }

        string? model = null;
        string? effort = null;
        if (role == AgentRole.Implementer)
        {
            // The task's own model: and effort: labels decide here, unless a flag of the command wins.
            var resolved = Models.ModelResolver.Resolve(_config, Models.ModelRole.Implementer, await LabelsAsync(id, ct).ConfigureAwait(false), cli: options.ModelSelection);
            model = resolved.Model;
            effort = resolved.Effort;
        }
        else if (role == AgentRole.ReviewGuide)
        {
            var guideDefault = Models.KnownModels.Default.ReviewGuideDefault;
            model = roleConfig.Model ?? _config.Model ?? guideDefault?.Model;
            effort = _config.Effort ?? guideDefault?.Effort;
        }

        if (overrides is not null)
        {
            model = overrides.Model;
        }

        var request = new AgentRunRequest(
            role,
            workingDirectory,
            overrides?.SystemPrompt ?? PromptLibrary.SystemPrompt(role),
            prompt,
            roleConfig,
            writablePaths,
            overrides?.OutputSchema ?? PromptLibrary.OutputSchema(role),
            runDirectory,
            _config.RiskPaths.Concat(ContextPaths.ProtectedPatterns(_config.Context)).Distinct(StringComparer.Ordinal).ToList(),
            mcpServers,
            configuredCommands,
            model,
            effort,
            sessionId,
            resumeSession,
            images?.Select(i => i.Path).Distinct(StringComparer.Ordinal).ToList(),
            Environment: environment,
            ReadOnlyFolders: readOnlyFolders,
            GateOnlyTestCommand: gateOnly ? _config.Commands!.Test : null,
            GuardedTestCommand: writesCode ? _config.Commands?.Test : null,
            SignIn: signIn,
            MaxCostUsd: overrides is null && role == AgentRole.Investigate ? _config.Investigate.MaxCostUsd : null,
            SecretFilesReadable: _config.SecretFilesReadable,
            Runner: Config.RunnerKinds.Resolve(_config, roleConfig),
            ApiKeyVariable: Config.RunnerKinds.KeyVariable(_config),
            AllowedUrlHosts: _config.AllowedUrlHosts,
            KnowledgeFolder: _config.Kb?.Folder,
            TestSlotCommand: _config.Commands?.Test ?? string.Empty,
            TestSlotWait: () => new AgentTestSlotWait(id, roleName, note => ReportGateStep(id, note), Write, GateWaited));

        AgentRunResult result;
        var step = AgentRunRecorder?.Begin(id, recordAs ?? (roleName == "implementer" ? Runs.AgentRunRoles.Builder : roleName), round, slice);
        try
        {
            result = await options.Runner.RunAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, ex.Message);
        }
        catch (OperationCanceledException)
        {
            step?.Stop();
            throw;
        }

        // A timeout says what the run was doing; a test loop also changes the prompt of the next run.
        result = await TimeoutReport.DescribeAsync(result, runDirectory, workingDirectory, _config.Commands?.Test ?? string.Empty, ct).ConfigureAwait(false);
        if (result.Kind == AgentFailureKind.TestLoop)
        {
            Write($"{id}: the {roleName} run was stopped by its time limit while it repeated the test suite; the next prompt asks for filtered tests only");
            await File.WriteAllTextAsync(Path.Combine(runFolder, TimeoutReport.TestLoopFileName), result.Error, ct).ConfigureAwait(false);
        }

        // The harness checks what the agent did (the red-test step may only write tests); a problem fails the run.
        if (postCheck is not null && result.Succeeded && await postCheck().ConfigureAwait(false) is { } problem)
        {
            result = result with { Succeeded = false, Error = problem };
        }

        step?.End(result);

        // With two sign-ins a limit message alone does not say which one was out; the job log names it.
        if (result.SignIn is { } usedSignIn)
        {
            Write(Jobs.JobLogLines.SignIn(id, roleName, usedSignIn));
        }

        await AppendRunLogAsync(runFolder, number, role, result, options.Clock ?? TimeProvider.System, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>The files changed in a worktree (modified, added, deleted, renamed from and to, untracked), relative to its root.</summary>
    private static async Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, CancellationToken ct)
    {
        // GitClient.RunAsync runs with hooks and core.fsmonitor off: no repository program starts here (ADR 0327).
        var status = await Autopilot.Core.Git.GitClient.RunAsync(
            worktree, ["-c", "core.quotepath=false", "status", "--porcelain", "-z", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (!status.Succeeded)
        {
            throw new InvalidOperationException($"git status failed in the worktree: {status.Output}");
        }

        var files = new List<string>();
        var entries = status.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4)
            {
                continue;
            }

            files.Add(entry[3..]);

            // A rename or copy lists its old path as the next entry.
            if (entry[0] is 'R' or 'C' && i + 1 < entries.Length)
            {
                files.Add(entries[++i]);
            }
        }

        return files;
    }

    /// <summary>
    /// Puts the given worktree files back as they are at HEAD: a tracked file is restored (also its index entry), a file HEAD does not
    /// have is deleted. The paths are relative to the worktree root.
    /// </summary>
    private static async Task RevertFilesAsync(string worktree, IReadOnlyList<string> files, CancellationToken ct)
    {
        var root = Path.GetFullPath(worktree);
        foreach (var file in files)
        {
            var full = Path.GetFullPath(Path.Combine(root, file));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var inHead = await Autopilot.Core.Git.GitClient.RunAsync(worktree, ["cat-file", "-e", $"HEAD:{file.Replace('\\', '/')}"], ct).ConfigureAwait(false);
            if (inHead.Succeeded)
            {
                // post-checkout must not run as the owner, with or without sandbox.runAs.
                await Autopilot.Core.Git.GitClient.RunAsync(worktree, ["checkout", "HEAD", "--", file], ct).ConfigureAwait(false);
            }
            else
            {
                await Autopilot.Core.Git.GitClient.RunAsync(worktree, ["rm", "--cached", "--ignore-unmatch", "-q", "--", file], ct).ConfigureAwait(false);
                if (File.Exists(full))
                {
                    File.Delete(full);
                }
            }
        }
    }
}
