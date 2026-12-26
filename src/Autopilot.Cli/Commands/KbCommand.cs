using System.CommandLine;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Local;

namespace Autopilot.Cli.Commands;

/// <summary><c>kb index</c> and <c>kb search &lt;query&gt;</c>: the knowledge base search index.</summary>
public static class KbCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var index = new Command("index", "Rebuild the knowledge base search index. Forces a rebuild of every file and prints the counts.");
        index.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var result = KbIndex.Build(target.RepoRoot, DbPath(target), force: true);
            await context.Out.WriteLineAsync($"Indexed {result.Indexed}, skipped {result.Skipped}, removed {result.Removed} file(s).").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var query = new Argument<string>("query") { Description = "Words to search for." };
        var kind = new Option<string?>("--kind") { Description = "Only entries of this kind." };
        var tag = new Option<string?>("--tag") { Description = "Only entries with this tag." };
        var limit = new Option<int>("--limit") { Description = "Most chunks to show.", DefaultValueFactory = _ => 10 };
        var search = new Command("search", "Search the knowledge base; prints ranked chunks with the path and a snippet. Builds or refreshes the index first.")
        {
            query,
            kind,
            tag,
            limit,
        };
        search.SetAction(async (parse, ct) =>
        {
            var max = parse.GetValue(limit);
            if (max < 1) throw new UsageException("--limit must be at least 1.");
            var target = projectOption.Resolve(parse);
            var db = DbPath(target);
            var existed = File.Exists(db);
            var built = KbIndex.Build(target.RepoRoot, db);
            if (!existed) await context.Out.WriteLineAsync($"No index yet; built it ({built.Indexed} file(s)).").ConfigureAwait(false);
            var hits = KbIndex.Search(db, parse.GetValue(query)!, parse.GetValue(kind), parse.GetValue(tag), max);
            if (hits.Count == 0)
            {
                await context.Out.WriteLineAsync("No matches.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var n = 1;
            foreach (var hit in hits)
            {
                await context.Out.WriteLineAsync($"{n++}. {hit.Path} [{hit.Kind}] # {hit.Heading}").ConfigureAwait(false);
                await context.Out.WriteLineAsync($"   {hit.Snippet}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });

        return new Command("kb", "Search the project knowledge base.") { index, search, ProposalsCommand(projectOption, context), MigrateContextCommand(projectOption, context), KeeperCommand(projectOption, context), KeeperStatsCommand(projectOption, context) };
    }

    private static Command KeeperStatsCommand(ProjectOptions projectOption, CliContext context)
    {
        var stats = new Command("keeper-stats", "Show how many proposals of each knowledge keeper prompt version were accepted, rejected or are pending, and the acceptance rate (accepted / (accepted + rejected)).");
        stats.SetAction(async (parse, ct) =>
        {
            var (project, workspace) = projectOption.Resolve(parse).RequireRegistered();
            var rows = new KbProposalStore(workspace, project.Key).KeeperStats();
            if (rows.Count == 0)
            {
                await context.Out.WriteLineAsync("No knowledge base proposals yet.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync("version       accepted  rejected  pending  rate").ConfigureAwait(false);
            foreach (var r in rows)
            {
                var version = r.Version.Length == 0 ? "(none)" : r.Version;
                var rate = r.Rate is { } value ? value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "-";
                await context.Out.WriteLineAsync($"{version,-12}  {r.Accepted,8}  {r.Rejected,8}  {r.Pending,7}  {rate}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return stats;
    }

    private static Command KeeperCommand(ProjectOptions projectOption, CliContext context)
    {
        var trigger = new Option<string>("--trigger")
        {
            Description = "What started this run: manual, pool-run or daily. Recorded with the outcome.",
            DefaultValueFactory = _ => KbKeeperTriggers.Manual,
            Hidden = true,
        };
        var run = new Command("keeper", "Run the knowledge keeper now: it reads the tasks merged since its last run and stores proposals. It skips when nothing was merged and stops when the pool's agent run budget is used up. It never writes knowledge base files.") { trigger };
        run.SetAction(async (parse, ct) =>
        {
            var triggerName = parse.GetValue(trigger) ?? KbKeeperTriggers.Manual;
            var target = NightJobFailureFile.Open(projectOption, parse, Autopilot.Core.Scheduling.ScheduleFailureMarkers.KeeperJob, triggerName == "daily");
            await RunKeeperAsync(target, context, triggerName, ct).ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return run;
    }

    /// <summary>
    /// The one hook <c>pool run</c> calls once its report is written. Nothing merged: no keeper run. Otherwise the keeper runs, the
    /// proposals that wait are added to POOL-REPORT.md, and any trouble is only printed, so the pool's exit code never changes.
    /// </summary>
    internal static async Task AfterPoolRunAsync(ProjectTarget target, CliContext context, int merged, CancellationToken ct)
    {
        if (merged == 0)
        {
            return;
        }

        try
        {
            await RunKeeperAsync(target, context, KbKeeperTriggers.AfterPoolRun, ct).ConfigureAwait(false);
            var (project, workspace) = target.RequireRegistered();
            var report = Path.Combine(workspace.ProjectFolder(project.Key), Autopilot.Core.Pool.PoolRunner.ReportFileName);
            if (File.Exists(report))
            {
                await File.AppendAllTextAsync(report, "\n" + KbKeeperTrigger.WaitingLine(new KbProposalStore(workspace, project.Key)) + "\n", ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await context.Error.WriteLineAsync("Knowledge keeper did not run: " + ex.Message).ConfigureAwait(false);
        }
    }

    /// <summary>One keeper run for a trigger. It reads merged tasks, spends one agent run of the pool's budget, stores proposals and records the outcome with its reason. No knowledge base file is written.</summary>
    internal static async Task<KbKeeperRunRecord> RunKeeperAsync(ProjectTarget target, CliContext context, string trigger, CancellationToken ct)
    {
        {
            var (project, workspace) = target.RequireRegistered();
            var config = Autopilot.Core.Config.ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var tasks = target.LocalTasks;
            Autopilot.Core.Roles.FinishedTask Describe(string id)
            {
                var title = "Task " + id;
                var text = "";
                if (tasks is not null && Autopilot.Core.Tasks.LocalTaskService.TryParseNumber(id, out var number) && tasks.Get(number) is { } task)
                {
                    title = task.Title;
                    text = task.Body;
                }

                var (stat, paths) = MergedDiff(target.RepoRoot, id);
                return new Autopilot.Core.Roles.FinishedTask(id, title, "")
                {
                    Text = text,
                    DiffSummary = stat,
                    ChangedPaths = paths,
                };
            }

            var keeper = new Autopilot.Core.Roles.ClaudeKnowledgeKeeper(
                ProjectServices.CreateRunner(context, config, target.RepoRoot, target.DataFolder, workspace), target.RepoRoot, Path.Combine(workspace.ProjectFolder(project.Key), "kb-keeper"));
            var maintenance = new KbMaintenanceRun(
                new PoolMergedTaskSource(new Autopilot.Core.Pool.PoolRunEventStore(workspace, project.Key), Describe),
                keeper,
                new KbProposalStore(workspace, project.Key),
                new WorkspaceKbLastRunMarker(new Autopilot.Core.Workspace.WorkspaceSettings(workspace), project.Key),
                new PoolAgentRunBudget(new Autopilot.Core.Pool.PoolStateStore(workspace, project.Key), config.Pool.Budget.MaxAgentRuns, TimeProvider.System),
                () => KnowledgeScanner.Scan(target.RepoRoot).Entries,
                p => KbProposalApplier.CannotApplyReason(target.RepoRoot, p, dataFolder: target.DataFolder));
            var record = await new KbKeeperTrigger(maintenance, new WorkspaceKbKeeperRunLog(new Autopilot.Core.Workspace.WorkspaceSettings(workspace), project.Key))
                .RunAsync(trigger, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync("Knowledge keeper: " + KbKeeperTrigger.Describe(record)).ConfigureAwait(false);
            await context.Out.WriteLineAsync(KbKeeperTrigger.WaitingLine(new KbProposalStore(workspace, project.Key))).ConfigureAwait(false);
            return record;
        }
    }

    /// <summary>The stat and the changed paths of the pool's merge commit for a task ("merge task N"); empty when git finds none.</summary>
    internal static (string Stat, IReadOnlyList<string> Paths) MergedDiff(string repoRoot, string taskId)
    {
        string Git(params string[] args)
        {
            try
            {
                var info = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = repoRoot, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                foreach (var a in args) info.ArgumentList.Add(a);
                using var process = Autopilot.Core.Process.GitExecutable.Start(info);
                if (process is null) return "";
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                return process.ExitCode == 0 ? output : "";
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return "";
            }
        }

        var grep = "^chore: merge task " + System.Text.RegularExpressions.Regex.Escape(taskId.TrimStart('#')) + "$";
        var commit = Git("log", "-1", "--format=%H", "--grep=" + grep, "-E").Trim();
        if (commit.Length == 0) return ("", []);
        var stat = Git("diff", "--stat", commit + "^1", commit).Trim();
        var paths = Git("diff", "--name-only", commit + "^1", commit).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (stat, paths);
    }

    private static Command MigrateContextCommand(ProjectOptions projectOption, CliContext context)
    {
        var dryRun = new Option<bool>("--dry-run") { Description = "Show what would be written; change nothing." };
        var migrate = new Command("migrate-context",
            "Turn every file of the \"context\" setting into a knowledge entry (kind context, always true, full text, origin path). " +
            "Removes the setting only after every entry is written; never deletes the original files.")
        {
            dryRun,
        };
        migrate.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var result = KbContextMigration.Run(target.RepoRoot, target.DataFolder, parse.GetValue(dryRun));
            var output = context.Out;
            if (result.Steps.Count == 0 && result.Succeeded)
            {
                await output.WriteLineAsync("Nothing to migrate: the \"context\" setting is empty.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var step in result.Steps)
            {
                var what = step.AlreadyMigrated ? "already in" : result.DryRun ? "would write" : result.Succeeded ? "wrote" : "planned";
                await output.WriteLineAsync($"{step.Origin}: {what} {step.EntryPath}").ConfigureAwait(false);
            }

            if (!result.Succeeded)
            {
                foreach (var problem in result.Problems)
                {
                    await context.Error.WriteLineAsync(problem).ConfigureAwait(false);
                }

                await context.Error.WriteLineAsync("The \"context\" setting was kept.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            await output.WriteLineAsync(result.DryRun
                ? "Dry run: nothing was written and the \"context\" setting was kept."
                : "Removed the \"context\" setting. The original files were kept. Commit the new entries: agents read the knowledge base from the base commit.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return migrate;
    }

    private static Command ProposalsCommand(ProjectOptions projectOption, CliContext context)
    {
        KbProposalStore Store(ProjectTarget target)
        {
            var (project, workspace) = target.RequireRegistered();
            return new KbProposalStore(workspace, project.Key);
        }

        var list = new Command("list", "List the pending knowledge base proposals.");
        list.SetAction(async (parse, ct) =>
        {
            var pending = Store(projectOption.Resolve(parse)).List(KbProposalStatus.Pending);
            if (pending.Count == 0)
            {
                await context.Out.WriteLineAsync("No pending knowledge base proposals.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var p in pending)
            {
                await context.Out.WriteLineAsync($"{p.Id}  {p.Kind}  {p.TargetPath}  {p.Status.ToString().ToLowerInvariant()}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });

        var acceptId = new Argument<long>("id") { Description = "Proposal id." };
        var accept = new Command("accept", "Apply a pending proposal to the knowledge base files as an uncommitted change. Does not commit.") { acceptId };
        accept.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var id = parse.GetValue(acceptId);
            var store = Store(target);
            string? storeRoot = null;
            try { storeRoot = Autopilot.Core.Config.KbStorage.RootFor(Autopilot.Core.Config.ConfigLoader.Load(target.RepoRoot, target.DataFolder), target.DataFolder); }
            catch (Autopilot.Core.Config.ConfigException) { /* no readable settings: the repository */ }
            var pending = store.Get(id);
            if (storeRoot is not null && pending is not null && !KbProposalApplier.IsAdrPath(pending.TargetPath) && !Autopilot.Core.Knowledge.ProjectSkill.IsAddress(pending.TargetPath))
            {
                // The project keeps its knowledge in the workspace (ADR 0118): a copy of a repository-only entry is changed there.
                var inStore = KbProposalApplier.ResolveTarget(storeRoot, pending.TargetPath);
                var inRepo = KbProposalApplier.ResolveTarget(target.RepoRoot, pending.TargetPath);
                if (!File.Exists(inStore) && File.Exists(inRepo))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(inStore)!);
                    File.Copy(inRepo, inStore);
                }

                var saved = KbProposalApplier.Accept(store, storeRoot, id, DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().DateTime));
                await context.Out.WriteLineAsync($"Accepted proposal {id}: {saved.TargetPath} saved in the workspace.").ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            var done = KbProposalApplier.Accept(store, target.RepoRoot, id, DateOnly.FromDateTime(TimeProvider.System.GetLocalNow().DateTime), dataFolder: target.DataFolder);
            await context.Out.WriteLineAsync($"Accepted proposal {id}: {done.TargetPath} changed (not committed).").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var rejectId = new Argument<long>("id") { Description = "Proposal id." };
        var reject = new Command("reject", "Reject a pending proposal. No file changes; an equal proposal is not proposed again.") { rejectId };
        reject.SetAction(async (parse, ct) =>
        {
            var id = parse.GetValue(rejectId);
            KbProposalApplier.Reject(Store(projectOption.Resolve(parse)), id);
            await context.Out.WriteLineAsync($"Rejected proposal {id}.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        return new Command("proposals", "List, accept or reject knowledge base proposals.") { list, accept, reject };
    }

    private static string DbPath(ProjectTarget target) =>
        KbIndex.DbPath(ProjectPaths.OutFolder(target.RepoRoot, target.DataFolder));
}
