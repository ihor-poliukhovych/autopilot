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

        return new Command("kb", "Search the project knowledge base.") { index, search };
    }

    private static string DbPath(ProjectTarget target) =>
        KbIndex.DbPath(ProjectPaths.OutFolder(target.RepoRoot, target.DataFolder));
}
