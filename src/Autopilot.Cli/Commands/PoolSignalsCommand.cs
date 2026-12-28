using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Pool;

namespace Autopilot.Cli.Commands;

/// <summary><c>pool signals</c>: the task signals the self-check wrote (ADR 0054), for a person and for the daily review.</summary>
internal static class PoolSignalsCommand
{
    public const int DefaultHours = 24;

    private static readonly JsonSerializerOptions JsonOut = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Command Create(ProjectOptions options, CliContext context)
    {
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var hours = new Option<int>("--hours") { Description = "How many hours back to look.", DefaultValueFactory = _ => DefaultHours };
        var since = new Option<DateTimeOffset?>("--since") { Description = "Show signals written at or after this time (ISO 8601). Wins over --hours." };
        var until = new Option<DateTimeOffset?>("--until") { Description = "Show signals written before this time (ISO 8601). The default is now." };
        var command = new Command("signals", "Task signals the pool self-check wrote: tasks that look stuck, with the facts and where the evidence is. The default is the last 24 hours.") { json, hours, since, until };
        command.SetAction(async (parse, _) =>
        {
            var (project, workspace) = options.Resolve(parse).RequireRegistered();
            var back = parse.GetValue(hours);
            if (back < 1)
            {
                await context.Error.WriteLineAsync("--hours must be 1 or more.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var to = parse.GetValue(until);
            var from = parse.GetValue(since) ?? (to ?? TimeProvider.System.GetUtcNow()).AddHours(-back);
            var signals = TaskSignal.Since(new PoolRunEventStore(workspace, project.Key), from).Where(s => to is null || s.At < to).ToList();
            if (parse.GetValue(json))
            {
                var rows = signals.Select(s => new { taskId = s.TaskId, kind = s.Kind, verdict = s.Verdict, head = s.Head, at = s.At, facts = s.Facts, evidence = s.Evidence });
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(rows, JsonOut)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (signals.Count == 0)
            {
                await context.Out.WriteLineAsync("No task signals in this time.").ConfigureAwait(false);
            }

            foreach (var s in signals)
            {
                await context.Out.WriteLineAsync($"{s.At.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}Z  task {s.TaskId,-6} {s.Kind} ({s.Verdict}) on {s.ShortHead}").ConfigureAwait(false);
                foreach (var fact in s.Facts)
                {
                    await context.Out.WriteLineAsync("    " + fact).ConfigureAwait(false);
                }

                foreach (var path in s.Evidence)
                {
                    await context.Out.WriteLineAsync("    evidence: " + path).ConfigureAwait(false);
                }
            }

            return ExitCodes.Ok;
        });
        return command;
    }
}
