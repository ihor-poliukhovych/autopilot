using System.Diagnostics;
using System.Text;
using Autopilot.ClaudeCode.Hooks;
using Autopilot.ClaudeCode.TestSlots;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode;

/// <summary>Runs one agent role as a headless <c>claude -p</c> process behind the PreToolUse hook.</summary>
public sealed class ClaudeCodeRunner(ClaudeCodeRunnerOptions options) : IAgentRunner
{
    public ClaudeCodeRunnerOptions Options { get; } = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>
    /// Resume (<c>--resume</c> of a stored session), tokens (the CLI's <c>usage</c>), the tool allow-list (<c>--tools</c>,
    /// <c>--allowedTools</c> and the PreToolUse hook) and read-only runs (the hook denies every write when no path is
    /// writable). Streaming is not declared: the runner starts <c>claude -p --output-format json</c> and gets the whole
    /// result when the process ends.
    /// </summary>
    public AgentCapabilities Capabilities =>
        AgentCapabilities.Resume | AgentCapabilities.ReportsTokens | AgentCapabilities.EnforcesToolAllowList | AgentCapabilities.ReadOnlyRun;

    public async Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await RunOnceAsync(request, ct).ConfigureAwait(false);

        // ADR 0074, ADR 0348: a usage limit, an ended plan or a lost login takes that sign-in out of the rotation, not the pool. A run that was
        // not resuming a stored session starts again at once on another sign-in (a new session there); a resumed run
        // cannot read its session on another sign-in, so its caller starts a new session. With no sign-in added nothing changes.
        for (var tries = 0; Options.SignIns is { HasConfigured: true } rotation && result.SignIn is { } used; tries++)
        {
            if (result.Succeeded)
            {
                rotation.MarkWorking(used);
                break;
            }

            var reason = InfrastructureErrors.ClassifyRun(result);
            if (result.Kind == AgentFailureKind.PlanEnded)
            {
                rotation.MarkPlanEnded(used);
            }
            else if (reason == UsageLimit.Reason)
            {
                rotation.MarkLimited(used, UsageLimit.ParseResetTime(result.Error, TimeProvider.System), reason);
            }
            else if (InfrastructureErrors.IsAccountProblem(reason))
            {
                rotation.MarkLost(used, reason!);
            }
            else
            {
                break;
            }

            if (request.ResumeSession || tries >= rotation.List().Count || !rotation.AnyAvailable() || ct.IsCancellationRequested)
            {
                break;
            }

            result = await RunOnceAsync(request with { SignIn = null }, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>One run. The run's mcp.json can hold expanded env values (ADR 0245), so it is deleted when the run ends, whatever the end.</summary>
    private async Task<AgentRunResult> RunOnceAsync(AgentRunRequest request, CancellationToken ct)
    {
        // A run that was killed hard never cleaned up after itself (ADR 0287).
        SweepSessions();

        // A run without a session id gets a new one, and this runner deletes that session when the run ends. A session id
        // given by the caller (a pipeline session a retry may resume) stays while its checkpoint holds it.
        bool owned = string.IsNullOrWhiteSpace(request.SessionId);
        if (owned)
        {
            request = request with { SessionId = Guid.NewGuid().ToString(), ResumeSession = false };
        }

        var stored = new StoredSession(request.SessionId!, owned);
        try
        {
            return await RunOnceCoreAsync(request, stored, ct).ConfigureAwait(false);
        }
        finally
        {
            DeleteMcpConfig(request);
            EndSession(stored);
        }
    }

    public void SweepSessions() => Options.Sessions?.Sweep(Options.Log);

    /// <summary>The session of one run; <see cref="ConfigFolder"/> stays null while claude was not about to start.</summary>
    private sealed class StoredSession(string id, bool owned)
    {
        public string Id { get; } = id;

        public bool Owned { get; } = owned;

        public string? ConfigFolder { get; set; }
    }

    // The folder the child process reads: a relative CLAUDE_CONFIG_DIR is relative to the folder it starts in.
    private void BeginSession(StoredSession stored, AgentRunRequest request, string? signInFolder, string childWorkingDirectory)
    {
        stored.ConfigFolder = Path.GetFullPath(signInFolder ?? DefaultConfigFolder(), childWorkingDirectory);
        if (stored.Owned)
        {
            Options.Sessions?.Begin(stored.Id, stored.ConfigFolder);
            return;
        }

        // A caller's session is recorded only when the checkpoint of its run holds it: then it is known when it is dropped.
        if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.RunDirectory))) is { } runFolder
            && ClaudeSessionRecords.CheckpointHolds(runFolder, stored.Id))
        {
            Options.Sessions?.Begin(stored.Id, stored.ConfigFolder, runFolder);
        }
    }

    private void EndSession(StoredSession stored)
    {
        if (stored.ConfigFolder is null)
        {
            return;
        }

        if (!stored.Owned)
        {
            Options.Sessions?.Release(stored.Id);
        }
        else if (Options.Sessions?.Delete(stored.Id, Options.Log) != true
            && ClaudeSessionCleanup.Delete(stored.ConfigFolder, stored.Id, Options.Log))
        {
            // No record, or one that cannot be read any more: the run still knows what it made.
            Options.Sessions?.Remove(stored.Id);
        }
    }

    private string DefaultConfigFolder() =>
        (Options.GetEnvironmentVariable ?? Environment.GetEnvironmentVariable)("CLAUDE_CONFIG_DIR") is { Length: > 0 } moved
            ? moved
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    /// <summary>The version check is a courtesy: whatever it throws is no answer and never fails the run.</summary>
    private static async Task<string?> ReadVersionSafeAsync(Func<string, CancellationToken, Task<string?>> readVersion, string executable, CancellationToken ct)
    {
        try
        {
            return await readVersion(executable, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void DeleteMcpConfig(AgentRunRequest request)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(request.RunDirectory))
            {
                File.Delete(ClaudeRunFiles.For(request.RunDirectory).McpConfigFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The file is only deleted as a precaution; a locked file is left for the folder clean-up.
        }
    }

    private async Task<AgentRunResult> RunOnceCoreAsync(AgentRunRequest request, StoredSession stored, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();

        string? problem = Validate(request);
        if (problem is not null)
        {
            return ClaudeResultParser.Failure(problem, clock.Elapsed);
        }

        // ADR 0195: a run on an api runner does not start without its key variable; the failure never holds the value.
        Func<string, string?> getEnvironment = Options.GetEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        string runnerKind = request.Runner ?? RunnerKinds.Subscription;
        string keyVariable = string.IsNullOrWhiteSpace(request.ApiKeyVariable) ? RunnerKinds.DefaultKeyVariable : request.ApiKeyVariable;
        if (RunnerKinds.MissingKeyProblem(runnerKind, keyVariable, getEnvironment) is { } keyProblem)
        {
            return ClaudeResultParser.Failure(keyProblem, clock.Elapsed);
        }

        string? executable = ClaudeExecutableResolver.Resolve(Options.ClaudeExecutable);
        if (executable is null)
        {
            return ClaudeResultParser.Failure(
                $"Claude Code was not found (\"{Options.ClaudeExecutable}\"). Install it or set the full path of claude (claude.exe on Windows).",
                clock.Elapsed);
        }

        if (Options.ReadVersion is { } readVersion
            && Autopilot.Core.Evals.TestedClaudeCode.LacksOnFailure(await ReadVersionSafeAsync(readVersion, executable, ct).ConfigureAwait(false)))
        {
            // ADR 0299 says the run log; Options.Log is the error output of the command (context.Error), not the run log.
            Options.Log?.Invoke($"warning: {Autopilot.Core.Evals.TestedClaudeCode.HookFailureWarning}. Update Claude Code (claude update).");
        }

        ClaudeRunFiles files = ClaudeRunFileWriter.Write(request, Options);
        IReadOnlyList<string> arguments = ClaudeArgumentBuilder.Build(request, files, Options);

        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetFullPath(request.WorkingDirectory),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        ClaudeEnvironment.ApplyForRun(startInfo.Environment, [.. Options.PassEnvironment, .. request.PassEnvironment ?? []], request.Environment);
        if (ClaudeEnvironment.ApplyRunner(startInfo.Environment, runnerKind, keyVariable, getEnvironment) is { } runnerProblem)
        {
            return ClaudeResultParser.Failure(runnerProblem, clock.Elapsed);
        }

        // The sign-in of this run (ADR 0074): the one a resumed session started on, else the next in turn. Only the
        // subscription runner has sign-ins.
        string? signInName = null;
        string? signInFolder = null;
        if (Options.SignIns is { } rotation && runnerKind == RunnerKinds.Subscription)
        {
            var signIn = request.SignIn is { } wanted ? rotation.Find(wanted) : rotation.Next();
            if (signIn is null)
            {
                return ClaudeResultParser.Failure($"The sign-in \"{request.SignIn}\" is not in the workspace list any more, so its session cannot be resumed.", clock.Elapsed);
            }

            signInName = signIn.Name;
            signInFolder = signIn.ConfigFolder;
            if (ClaudeAuth.ConfigFolderEnvironment(signIn.ConfigFolder) is { } folderVariables)
            {
                foreach (var (name, value) in folderVariables)
                {
                    startInfo.Environment[name] = value;
                }
            }
        }

        BeginSession(stored, request, signInFolder, startInfo.WorkingDirectory);
        Options.ConfigureProcess?.Invoke(startInfo);

        // The project's roles.<role>.timeoutMinutes wins; without it the runner's own timeout, then the role's default.
        TimeSpan limit = request.RoleConfig.TimeoutMinutes is { } minutes
            ? TimeSpan.FromMinutes(minutes)
            : Options.Timeout ?? request.RoleConfig.TimeoutFor(request.Role);
        using var deadline = new AgentRunDeadline(limit, Options.Clock);
        await using var testSlots = ServeTestSlots(request, files, deadline);

        var containment = Autopilot.Core.Process.ProcessContainment.Current;
        Process startedProcess;
        try
        {
            containment?.Prepare(startInfo);
            startedProcess = Autopilot.Core.Process.ProcessStarter.Start(startInfo)
                ?? throw new InvalidOperationException("The process did not start.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ClaudeResultParser.Failure($"Could not start Claude Code at \"{executable}\": {ex.Message}", clock.Elapsed);
        }

        using var process = startedProcess;
        Options.Sessions?.AddOwner(stored.Id, process.Id);

        using var lease = containment?.Attach(process);

        TextCapture stdoutCapture = TextCapture.Start(process.StandardOutput);
        TextCapture stderrCapture = TextCapture.Start(process.StandardError);

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        bool expectAnswer = !string.IsNullOrWhiteSpace(request.OutputJsonSchema);
        (System.Text.Json.JsonElement Answer, string Text)? answered = null;
        bool killed = false;
        try
        {
            try
            {
                await process.StandardInput.WriteAsync(request.Prompt.AsMemory(), linked.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(linked.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // The process exited before reading its input; its output says why.
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // Closing flushes what is left; if the process is already gone the pipe is broken (seen on macOS).
                }
            }

            Task exit = process.WaitForExitAsync(linked.Token);
            if (expectAnswer)
            {
                TimeSpan poll = TimeSpan.FromMilliseconds(Math.Clamp(Options.AnswerGrace.TotalMilliseconds / 4, 50, 5000));
                while (answered is null && !exit.IsCompleted)
                {
                    await Task.WhenAny(exit, Task.Delay(poll, linked.Token)).ConfigureAwait(false);
                    if (!exit.IsCompleted && !linked.IsCancellationRequested)
                    {
                        answered = FinalAnswerFile.TryRead(files.RunDirectory, Options.AnswerGrace);
                    }
                }
            }

            if (answered is null)
            {
                await exit.ConfigureAwait(false);
            }
            else
            {
                Kill(process);
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            killed = true;
        }

        // The agent is gone, so its test run is too: another run of the machine may start now.
        if (testSlots is not null)
        {
            await testSlots.DisposeAsync().ConfigureAwait(false);
        }

        // A grandchild can keep the pipes open after Claude Code is gone; wait for the readers for a
        // bounded time only, then go on with what was captured.
        string stdout = await stdoutCapture.TextAfterAsync(ProcessRunner.ReaderGracePeriod).ConfigureAwait(false);
        string stderr = await stderrCapture.TextAfterAsync(ProcessRunner.ReaderGracePeriod).ConfigureAwait(false);
        await File.WriteAllTextAsync(files.StdoutFile, stdout, CancellationToken.None).ConfigureAwait(false);
        await File.WriteAllTextAsync(files.StderrFile, stderr, CancellationToken.None).ConfigureAwait(false);

        if (killed)
        {
            ct.ThrowIfCancellationRequested();

            // The time limit came during the grace period: the answer is there, so the run is finished.
            answered = expectAnswer ? FinalAnswerFile.TryRead(files.RunDirectory, TimeSpan.Zero) : null;
        }

        if (answered is { } final)
        {
            // Claude Code printed no result, so turns, tokens and cost are unknown.
            return new AgentRunResult(true, final.Text, final.Answer, 0, TokenUsage.Zero, clock.Elapsed, null, null, SignIn: signInName);
        }

        if (killed)
        {
            return ClaudeResultParser.Failure(
                Autopilot.Core.Pool.AgentTimeout.Message(limit),
                clock.Elapsed,
                AgentFailureKind.Timeout) with { SignIn = signInName };
        }

        AgentRunResult result = ClaudeResultParser.Parse(
            stdout,
            stderr,
            process.HasExited ? process.ExitCode : -1,
            clock.Elapsed,
            expectStructuredOutput: !string.IsNullOrWhiteSpace(request.OutputJsonSchema));
        return CheckHookRan(ExplainSignIn(result, executable), files) with { SignIn = signInName };
    }

    /// <summary>
    /// Adds to a sign-in error which program the run started and which config folder it read, so a person can see why
    /// a sign-in they made is not the one the agents use.
    /// </summary>
    public static AgentRunResult ExplainSignIn(AgentRunResult result, string executable)
    {
        ArgumentNullException.ThrowIfNull(result);
        var reason = InfrastructureErrors.Classify(result.Error);
        return !InfrastructureErrors.EndsByItself(reason) && InfrastructureErrors.IsAccountProblem(reason)
            ? result with { Error = $"{result.Error!.TrimEnd().TrimEnd('.')}. {ClaudeAuth.Setup(executable).Explain()}" }
            : result;
    }

    /// <summary>
    /// More than one turn means the agent called at least one tool, so the hook must have logged a
    /// decision. When it did not, the hook was not in force (for example Claude Code did not load the
    /// settings), and the run cannot be trusted.
    /// </summary>
    public static AgentRunResult CheckHookRan(AgentRunResult result, ClaudeRunFiles files)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(files);
        if (result.Turns <= 1)
        {
            return result;
        }

        string log = Path.Combine(files.RunDirectory, PreToolUseHook.LogFileName);
        bool hasEntries = File.Exists(log) && new FileInfo(log).Length > 0;
        if (hasEntries)
        {
            return result;
        }

        return result with
        {
            Succeeded = false,
            Error = $"the policy hook did not run: Claude Code reported {result.Turns} turns but {PreToolUseHook.LogFileName} is missing or empty, so the run is not trusted.",
            Kind = AgentFailureKind.Policy,
        };
    }

    /// <summary>Answers the full test runs of this agent, which wait for a test slot of the machine (ADR 0343). Null: they are not limited.</summary>
    private AgentTestSlotServer? ServeTestSlots(AgentRunRequest request, ClaudeRunFiles files, AgentRunDeadline deadline) =>
        Options.TestSlots is not { } slots || request.TestSlotCommand is null
            ? null
            : AgentTestSlotServer.Start(files.RunDirectory, slots, Options.MaxConcurrentTestSteps, () => new TestSlotPause(deadline, request.TestSlotWait), Options.Log);

    private static string? Validate(AgentRunRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.WorkingDirectory) || !Directory.Exists(request.WorkingDirectory))
        {
            return $"The working directory \"{request.WorkingDirectory}\" does not exist.";
        }

        if (string.IsNullOrWhiteSpace(request.RunDirectory))
        {
            return "The run directory is not set.";
        }

        string work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.WorkingDirectory)) + Path.DirectorySeparatorChar;
        string run = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.RunDirectory)) + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (run.StartsWith(work, comparison))
        {
            return $"The run directory \"{request.RunDirectory}\" must be outside the working directory, so the agent cannot change its own policy.";
        }

        return null;
    }

    /// <summary>Kills the process tree and waits at most 10 s for it to exit. Never throws.</summary>
    private static void Kill(Process process)
    {
        ProcessRunner.Kill(process);
        try
        {
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // Already gone or not ours to wait for; the capped reader waits end the run.
        }
    }
}
