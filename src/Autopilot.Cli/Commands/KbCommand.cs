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

        return new Command("kb", "Search the project knowledge base.") { index, search, ProposalsCommand(projectOption, context), MigrateContextCommand(projectOption, context) };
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
            var done = KbProposalApplier.Accept(Store(target), target.RepoRoot, id, DateOnly.FromDateTime(DateTime.Now));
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
