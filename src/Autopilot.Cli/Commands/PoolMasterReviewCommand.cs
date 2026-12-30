using System.CommandLine;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Settings;
using Autopilot.Core.Tasks;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>pool master-review</c>: the pool master answers the needs-human Inbox questions of tasks outside the pool, under the
/// pool's rules, and waits for it. The web page starts this command in the background.
/// </summary>
internal static class PoolMasterReviewCommand
{
    private static readonly JsonSerializerOptions JsonOut = Autopilot.Core.SharedFormats.IndentedWebJson;

    public static Command Create(ProjectOptions options, CliContext context)
    {
        var id = new Option<string?>("--id") { Description = "Review only the question of this task." };
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var claim = new Option<string?>("--claim") { Description = "The claim a web start made before it launched this process.", Hidden = true };
        var arrivals = new Option<bool>("--arrivals") { Description = "Review only the questions the master has not looked at yet.", Hidden = true };
        var command = new Command("master-review",
            "Let the pool master answer the Inbox questions of tasks outside the pool, under the pool's rules (always-ask categories, stayHuman, security, risk paths and paid work stay with a person; the decision limit and the agent-run budget apply). Each answer is a decision with Undo. Nothing is added to the pool. Exit 0 when the review ran, also when some questions stay.")
        { id, json, claim, arrivals };
        command.SetAction(async (parse, ct) =>
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            var asJson = parse.GetValue(json);

            void EndClaim(string? token, string reason)
            {
                // A web start claimed the review before it launched this process: free the claim when the review never began.
                if (token is not null)
                {
                    new PoolStateStore(workspace, project.Key).Review().End(token, reason, TimeProvider.System.GetUtcNow());
                }
            }
            try
            {
                var result = await RunAsync(target, project, workspace, context, parse.GetValue(id), parse.GetValue(claim), asJson, parse.GetValue(arrivals), ct).ConfigureAwait(false);
                if (asJson)
                {
                    await context.Out.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        lines = result.Lines.Select(l => new { l.Id, l.Outcome, l.Text }),
                        answered = result.Answered,
                        left = result.Left,
                        held = result.Held,
                        summary = result.Summary,
                    }, JsonOut)).ConfigureAwait(false);
                }
                else
                {
                    await context.Out.WriteLineAsync(result.Summary).ConfigureAwait(false);
                }

                return ExitCodes.Ok;
            }
            catch (Exception ex) when (ex is MasterReviewRefusedException or MasterReviewRunningException)
            {
                EndClaim(parse.GetValue(claim), ex.Message);
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or UsageException))
            {
                EndClaim(parse.GetValue(claim), $"The review stopped on an error: {ex.Message}");
                throw;
            }
        });
        return command;
    }

    internal static async Task<MasterReviewResult> RunAsync(ProjectTarget target, Autopilot.Core.Workspace.ProjectRecord project, Autopilot.Core.Workspace.Workspace workspace,
        CliContext context, string? id, string? claim, bool quiet, bool arrivals, CancellationToken ct, IReadOnlySet<string>? only = null)
    {
        var clock = TimeProvider.System;
        if (target.LocalTasks is not { } local)
        {
            throw new MasterReviewRefusedException("The master reviews the questions of a project's own task list only; the questions of tracker items stay with a person.");
        }

        var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
        var state = new PoolStateStore(workspace, project.Key);
        // A cheap refusal before the agent machinery is built.
        if (!PoolMasterReview.MasterOn(config.Pool, state))
        {
            throw new MasterReviewRefusedException("The pool master is off in the pool settings.");
        }

        var repoRoot = await GitClient.FindRepositoryRootAsync(target.RepoRoot, ct).ConfigureAwait(false)
            ?? throw new MasterReviewRefusedException($"{target.RepoRoot} is not in a git repository.");
        var git = new GitClient(repoRoot, config.Identity is { } identity ? new GitIdentity(identity.Name, identity.Email) : null) { StripAgentTrailers = config.StripAgentTrailers, HooksOff = !string.IsNullOrWhiteSpace(config.Sandbox?.RunAs), PassEnvironment = config.PassEnvironment };
        var worktreeRoot = context.WorktreeRoot ?? GitClient.DefaultWorktreeRoot(repoRoot);
        var integration = new IntegrationService(workspace, project.Key, git, config, worktreeRoot);
        Autopilot.Core.Pipeline.AutopilotPipeline pipeline;
        try
        {
            pipeline = await ProjectServices.CreatePipelineAsync(target.RepoRoot, context, ct, null, target.DataFolder, target.LocalTasks,
                c => c with { FetchBeforeRun = false }, PipelineCommands.TriageLockFor(target, context),
                w => w is LocalTaskWorkItemSource ? w : new PoolNotesWorkItemSource(w, state), readTaskRelease: true,
                trackerCopies: ProjectServices.TrackerCopiesOf(target)).ConfigureAwait(false);
        }
        catch (ProjectSetupException ex)
        {
            throw new MasterReviewRefusedException(ex.Message);
        }

        var triage = new TriageStore(target.RepoRoot, target.DataFolder);
        var items = new LocalTaskWorkItemSource(local, triage);
        var settings = new ProjectSettingsService(target.RepoRoot, target.DataFolder);
        var current = config;
        PoolConfig ReadPool()
        {
            // Read again each time: the settings may change while the review runs. A bad file keeps the last good one.
            try
            {
                current = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            }
            catch (ConfigException)
            {
                // Keep the last good settings.
            }

            return current.Pool;
        }

        var agentRuns = new Autopilot.Core.Runs.AgentRunRecorder(new Autopilot.Core.Runs.AgentRunStore(workspace, project.Key), clock);
        var master = new ClaudePoolMaster(ProjectServices.CreateRunner(context, config, target.RepoRoot, target.DataFolder, workspace), config.Pool.Master, repoRoot,
            Path.Combine(workspace.ProjectFolder(project.Key), "pool-master"), PoolUnattendedCommands.ReadRules(settings),
            git, () => IntegrationService.StoredBranch(workspace, project.Key), worktreeRoot, agentRuns);
        pipeline.AgentRunRecorder = agentRuns;
        var taskLock = new TaskRunLock(workspace, context.IsProcessAlive);
        var runOptions = new PoolRunOptions
        {
            Config = ReadPool,
            RiskPaths = () => current.RiskPaths,
            StaleRetriageMax = () => current.Triage.AutoRetriageMax,
            Master = master,
            Tasks = new PipelinePoolTasks(pipeline, items, triage, target.LocalTasks, git, config, integration, state, clock),
            State = state,
            TaskLock = taskLock,
            IsProcessAlive = context.IsProcessAlive,
            Clock = clock,
            AgentRuns = agentRuns,
            TaskRuns = new Autopilot.Core.Runs.PipelineRunStore(workspace, project.Key),
        };
        var pool = new PoolService(workspace, project.Key);
        var runs = new Autopilot.Core.Runs.RunStore(workspace, project.Key);
        var review = new PoolMasterReview(runOptions,
            token => new WorkItemListService(items, triage, pool, runs).ListAsync(token),
            entries => MasterReviewScope.Create(entries, state, local, new QuestionDismissals(workspace, project.Key), taskLock, project.Key),
            triage);
        return await review.RunAsync(id, claim, quiet ? null : line => context.Out.WriteLine(line.ToString()), ct, arrivals, only).ConfigureAwait(false);
    }
}
