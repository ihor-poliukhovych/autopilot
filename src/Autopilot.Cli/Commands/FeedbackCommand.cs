using System.CommandLine;
using System.Text.Json;
using Autopilot.Core.Feedback;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>feedback add | list | show</c>: reports from a script or an agent. <c>add</c> redacts and stores the report and
/// prints it with a preview id; it never sends anything.
/// </summary>
public static class FeedbackCommand
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly string[] AttachmentExtensions = [".log", ".txt", ".md", ".json"];

    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var command = new Command("feedback", "Send a feedback or error report from a script: add (preview only), list, show.")
        {
            CreateAdd(projectOption, context),
            CreateConfirm(projectOption, context),
            CreateList(projectOption, context),
            CreateShow(projectOption, context),
        };
        return command;
    }

    private static FeedbackStore StoreOf(ProjectOptions projectOption, System.CommandLine.ParseResult parse)
    {
        var target = projectOption.Resolve(parse);
        return new FeedbackStore(Path.Combine(target.DataFolder ?? Path.Combine(target.RepoRoot, ".autopilot"), "feedback"));
    }

    private static Command CreateAdd(ProjectOptions projectOption, CliContext context)
    {
        var kind = new Option<string>("--kind") { Description = "bug, idea or question.", Required = true };
        var title = new Option<string>("--title") { Description = "A short title.", Required = true };
        var bodyFile = new Option<string>("--body-file") { Description = "A file with the text, or - for standard input.", Required = true };
        var task = new Option<int?>("--task") { Description = "The task number this is about." };
        var external = new Option<string>("--external") { Description = "The outside system and id, as <system>:<id>." };
        var attach = new Option<string[]>("--attach") { Description = "A log file or a run folder. Repeat for more.", AllowMultipleArgumentsPerToken = false };
        var json = new Option<bool>("--json") { Description = "Print the stored report as JSON." };
        var tokenEnv = new Option<string>("--token-env") { Description = "Name of the environment variable that will hold the tracker token (checked here, used by confirm). Its value is never read or printed." };

        var add = new Command("add", "Redact and store a report and print it exactly as it would be sent, with a preview id. Sends nothing.")
        {
            kind, title, bodyFile, task, external, attach, json, tokenEnv,
        };
        add.SetAction(async (parse, ct) =>
        {
            if (parse.GetValue(tokenEnv) is { } envName && !System.Text.RegularExpressions.Regex.IsMatch(envName, @"^[A-Za-z_][A-Za-z0-9_]{0,99}$"))
            {
                await context.Error.WriteLineAsync("--token-env must be the NAME of an environment variable, not the token.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            var store = StoreOf(projectOption, parse);
            var source = parse.GetValue(bodyFile)!;
            string body;
            if (source == "-")
            {
                body = await context.In.ReadToEndAsync(ct).ConfigureAwait(false);
            }
            else
            {
                if (!File.Exists(source))
                {
                    throw new UsageException($"The body file does not exist: {source}");
                }

                body = await File.ReadAllTextAsync(source, ct).ConfigureAwait(false);
            }

            var attachments = new List<FeedbackComposer.Attachment>();
            foreach (var path in parse.GetValue(attach) ?? [])
            {
                attachments.AddRange(ReadAttachments(path));
            }

            FeedbackReport report;
            try
            {
                if (store.List().Count(r => r.CreatedAt > TimeProvider.System.GetUtcNow().AddHours(-1)) >= FeedbackAudit.MaxPreviewsPerHour)
                {
                    throw new FeedbackException($"Rate limit: at most {FeedbackAudit.MaxPreviewsPerHour} previews per hour. Try again later.");
                }

                report = new FeedbackService(store, context.FeedbackAdapter).Preview(
                    parse.GetValue(kind), parse.GetValue(title), body, parse.GetValue(task), parse.GetValue(external), attachments, TimeProvider.System.GetUtcNow());
            }
            catch (FeedbackException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(report, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync(report.Text).ConfigureAwait(false);
            await context.Out.WriteLineAsync().ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Preview id: {report.Id}").ConfigureAwait(false);
            await context.Out.WriteLineAsync("Nothing was sent.").ConfigureAwait(false);
            return ExitCodes.Ok;
        });
        return add;
    }

    private static Command CreateConfirm(ProjectOptions projectOption, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "The preview id printed by 'feedback add'." };
        var tokenEnv = new Option<string>("--token-env") { Description = "Name of the environment variable that holds the tracker token. Its value is never printed." };
        var confirm = new Command("confirm", "Send the previewed text, unchanged, through the adapter. There is no --yes: preview first.") { id, tokenEnv };
        confirm.SetAction(async (parse, ct) =>
        {
            var store = StoreOf(projectOption, parse);
            var audit = new FeedbackAudit(store.Folder);
            try
            {
                var report = store.Get(parse.GetValue(id)!)
                    ?? throw new FeedbackException($"There is no report \"{parse.GetValue(id)}\". Run 'autopilot feedback add' first.");
                FeedbackService.Verify(report);

                var envName = parse.GetValue(tokenEnv);
                if (envName is not null)
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(envName, @"^[A-Za-z_][A-Za-z0-9_]{0,99}$"))
                    {
                        throw new FeedbackException("--token-env must be the NAME of an environment variable, not the token.");
                    }

                    // The CLI only checks that the variable is set. The adapter (IFeedbackAdapter) reads the
                    // value itself from the environment; the token is never passed through the CLI or the request.
                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(envName)))
                    {
                        throw new FeedbackException($"The environment variable {envName} is not set.");
                    }
                }

                var now = TimeProvider.System.GetUtcNow();
                if (audit.SendsInLastHour(now) >= FeedbackAudit.MaxSendsPerHour)
                {
                    throw new FeedbackException($"Rate limit: at most {FeedbackAudit.MaxSendsPerHour} reports per hour. Try again later.");
                }

                if (context.FeedbackAdapter is null)
                {
                    throw new FeedbackException("No feedback adapter is configured, so nothing can be sent.");
                }

                var updated = await new FeedbackService(store, context.FeedbackAdapter).ConfirmAsync(report.Id, envName, ct).ConfigureAwait(false);
                var ok = updated.AdapterResult!.Ok;
                var message = updated.AdapterResult.Message;
                audit.Record(new FeedbackAuditEntry(report.Id, now, report.Kind, report.TextSha256, ok, message, envName));

                if (!ok)
                {
                    await context.Error.WriteLineAsync($"The adapter did not accept the report: {message}").ConfigureAwait(false);
                    return ExitCodes.Failure;
                }

                await context.Out.WriteLineAsync($"Sent {updated.Id}: {message}").ConfigureAwait(false);
                if (updated.Created is { } shown)
                {
                    await context.Out.WriteLineAsync($"Created: {shown.Kind} {shown.Id} {shown.Url}".TrimEnd()).ConfigureAwait(false);
                }

                return ExitCodes.Ok;
            }
            catch (FeedbackException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        });
        return confirm;
    }

    private static Command CreateList(ProjectOptions projectOption, CliContext context)
    {
        var json = new Option<bool>("--json") { Description = "Print the reports as JSON." };
        var list = new Command("list", "List the stored reports, newest first.") { json };
        list.SetAction(async (parse, ct) =>
        {
            var reports = StoreOf(projectOption, parse).List();
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(reports, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            if (reports.Count == 0)
            {
                await context.Out.WriteLineAsync("No reports.").ConfigureAwait(false);
            }

            foreach (var r in reports)
            {
                await context.Out.WriteLineAsync($"{r.Id}  {r.Status,-9}  {r.Kind,-8}  {r.Title}").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return list;
    }

    private static Command CreateShow(ProjectOptions projectOption, CliContext context)
    {
        var id = new Argument<string>("id") { Description = "The preview id." };
        var json = new Option<bool>("--json") { Description = "Print the report as JSON." };
        var show = new Command("show", "Show one report: status, redacted text, adapter result and what it created.") { id, json };
        show.SetAction(async (parse, ct) =>
        {
            FeedbackReport? report;
            try
            {
                report = StoreOf(projectOption, parse).Get(parse.GetValue(id)!);
            }
            catch (FeedbackException ex)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            if (report is null)
            {
                await context.Error.WriteLineAsync($"There is no report \"{parse.GetValue(id)}\". Run 'autopilot feedback list'.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(report, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"{report.Id}  {report.Status}  {report.Kind}").ConfigureAwait(false);
            await context.Out.WriteLineAsync(report.Text).ConfigureAwait(false);
            if (report.AdapterResult is { } result)
            {
                await context.Out.WriteLineAsync($"Adapter: {(result.Ok ? "ok" : "failed")}: {result.Message}").ConfigureAwait(false);
            }

            if (report.Created is { } created)
            {
                await context.Out.WriteLineAsync($"Created: {created.Kind} {created.Id} {created.Url}".TrimEnd()).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });
        return show;
    }

    /// <summary>A file is one attachment; a folder gives its newest log-like files.</summary>
    private static IEnumerable<FeedbackComposer.Attachment> ReadAttachments(string path)
    {
        if (File.Exists(path))
        {
            yield return new FeedbackComposer.Attachment(Path.GetFileName(path), File.ReadAllText(path));
            yield break;
        }

        if (!Directory.Exists(path))
        {
            throw new UsageException($"The attachment does not exist: {path}");
        }

        var files = new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories)
            .Where(f => AttachmentExtensions.Contains(f.Extension, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(FeedbackComposer.MaxAttachmentFiles);
        foreach (var file in files)
        {
            yield return new FeedbackComposer.Attachment(Path.GetRelativePath(path, file.FullName), File.ReadAllText(file.FullName));
        }
    }
}
