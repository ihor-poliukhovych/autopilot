using System.CommandLine;
using System.Text.Json;
using Autopilot.AzureDevOps;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>ado workitem show|query|create|update|comment</c>. Every write command prints what it will do and only
/// does it with <c>--yes</c>; without it the command is a dry run (exit code 0, no write call).
/// <c>update</c> changes only the title, description and state.
/// </summary>
public static class AzureDevOpsWorkItemCommand
{
    private const int DefaultQueryTop = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Command Create(ProjectOptions options, CliContext context)
    {
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var yes = new Option<bool>("--yes") { Description = "Do the change. Without it the command only prints what it would do." };

        // show
        var showId = new Argument<int>("id") { Description = "The work item id." };
        var show = new Command("show", "Show one work item.") { showId, json };
        show.SetAction((parse, ct) => RunAsync(options, context, parse, async client =>
        {
            var id = parse.GetValue(showId);
            var items = await client.GetWorkItemsAsync([id], ct).ConfigureAwait(false);
            var item = items.FirstOrDefault(i => i.Id == id)
                ?? throw new AzureDevOpsException($"Work item {id} was not found.", null);
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(Summary(item), Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"Work item {item.Id}: {item.GetString("System.Title")}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Type:     {item.GetString("System.WorkItemType")}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"State:    {item.GetString("System.State")}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Assigned: {item.GetIdentityName("System.AssignedTo") ?? "-"}").ConfigureAwait(false);
            var text = item.GetString("System.Description");
            if (!string.IsNullOrWhiteSpace(text))
            {
                await context.Out.WriteLineAsync().ConfigureAwait(false);
                await context.Out.WriteLineAsync(text).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        }, ct));

        // query
        var wiql = new Argument<string>("wiql") { Description = "A WIQL query." };
        var top = new Option<int>("--top") { Description = "At most this many work items.", DefaultValueFactory = _ => DefaultQueryTop };
        var query = new Command("query", "Run a WIQL query and list the work items.") { wiql, top, json };
        query.SetAction((parse, ct) => RunAsync(options, context, parse, async client =>
        {
            var ids = await client.QueryWorkItemIdsAsync(parse.GetValue(wiql)!, parse.GetValue(top), ct).ConfigureAwait(false);
            var items = ids.Count == 0 ? [] : await client.GetWorkItemsAsync(ids, ct).ConfigureAwait(false);
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(items.Select(Summary), Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var item in items)
            {
                await context.Out.WriteLineAsync($"{item.Id,7}  {item.GetString("System.WorkItemType"),-12} {item.GetString("System.State"),-10} {item.GetString("System.Title")}").ConfigureAwait(false);
            }

            if (items.Count == 0)
            {
                await context.Out.WriteLineAsync("no work items").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        }, ct));

        // create
        var type = new Option<string>("--type") { Description = "The work item type.", DefaultValueFactory = _ => "Task" };
        var createTitle = new Option<string>("--title") { Description = "The title.", Required = true };
        var createDescription = new Option<string?>("--description") { Description = "The description (HTML)." };
        var create = new Command("create", "Create a work item.") { type, createTitle, createDescription, yes, json };
        create.SetAction((parse, ct) => RunAsync(options, context, parse, async client =>
        {
            var request = new WorkItemCreate(parse.GetValue(type)!, parse.GetValue(createTitle)!, parse.GetValue(createDescription));
            var plan = $"create a {request.Type} \"{request.Title}\"";
            if (!parse.GetValue(yes))
            {
                return await DryRunAsync(context, parse.GetValue(json), plan, new { type = request.Type, title = request.Title, description = request.Description }).ConfigureAwait(false);
            }

            var change = await client.CreateWorkItemAsync(request, ct).ConfigureAwait(false);
            return await PrintAsync(context, parse.GetValue(json), new { executed = true, change }, $"Created work item {change.Id} \"{request.Title}\".").ConfigureAwait(false);
        }, ct));

        // update
        var updateId = new Argument<int>("id") { Description = "The work item id." };
        var title = new Option<string?>("--title") { Description = "The new title." };
        var description = new Option<string?>("--description") { Description = "The new description (HTML)." };
        var state = new Option<string?>("--state") { Description = "The new state." };
        var update = new Command("update", "Change the title, description or state of a work item.") { updateId, title, description, state, yes, json };
        update.SetAction((parse, ct) => RunAsync(options, context, parse, async client =>
        {
            var id = parse.GetValue(updateId);
            var ops = new List<WorkItemPatchOp>();
            AddField(ops, "System.Title", parse.GetValue(title));
            AddField(ops, "System.Description", parse.GetValue(description));
            AddField(ops, "System.State", parse.GetValue(state));
            if (ops.Count == 0)
            {
                throw new ArgumentException("Nothing to update. Pass at least one of --title, --description or --state.");
            }

            var fields = ops.Select(o => o.Path["/fields/".Length..]).ToArray();
            var plan = $"update work item {id} ({string.Join(", ", fields)})";
            if (!parse.GetValue(yes))
            {
                return await DryRunAsync(context, parse.GetValue(json), plan, new { id, fields = ops.ToDictionary(o => o.Path["/fields/".Length..], o => o.Value) }).ConfigureAwait(false);
            }

            var rev = await client.UpdateWorkItemAsync(id, null, ops, false, ct).ConfigureAwait(false);
            return await PrintAsync(context, parse.GetValue(json), new { executed = true, id, rev, fields }, $"Updated work item {id} ({string.Join(", ", fields)}), revision {rev}.").ConfigureAwait(false);
        }, ct));

        // comment
        var commentId = new Argument<int>("id") { Description = "The work item id." };
        var text = new Option<string>("--text") { Description = "The comment text (HTML).", Required = true };
        var comment = new Command("comment", "Add a comment to a work item.") { commentId, text, yes, json };
        comment.SetAction((parse, ct) => RunAsync(options, context, parse, async client =>
        {
            var id = parse.GetValue(commentId);
            var body = parse.GetValue(text)!;
            if (string.IsNullOrWhiteSpace(body))
            {
                throw new ArgumentException("The comment text must not be empty.");
            }

            var plan = $"add a comment to work item {id}";
            if (!parse.GetValue(yes))
            {
                return await DryRunAsync(context, parse.GetValue(json), plan, new { id, text = body }).ConfigureAwait(false);
            }

            await client.AddCommentAsync(id, body, ct).ConfigureAwait(false);
            return await PrintAsync(context, parse.GetValue(json), new { executed = true, id, text = body }, $"Added a comment to work item {id}.").ConfigureAwait(false);
        }, ct));

        return new Command("workitem", "Azure DevOps work items: show, query, create, update, comment. Writes need --yes.") { show, query, create, update, comment };
    }

    private static void AddField(List<WorkItemPatchOp> ops, string field, string? value)
    {
        if (value is not null)
        {
            ops.Add(new WorkItemPatchOp("add", "/fields/" + field, value));
        }
    }

    private static object Summary(AdoWorkItem item) => new
    {
        id = item.Id,
        rev = item.Rev,
        type = item.GetString("System.WorkItemType"),
        state = item.GetString("System.State"),
        title = item.GetString("System.Title"),
        description = item.GetString("System.Description"),
        assignedTo = item.GetIdentityName("System.AssignedTo"),
    };

    private static async Task<int> DryRunAsync(CliContext context, bool json, string plan, object details)
    {
        await context.Out.WriteLineAsync(json
            ? JsonSerializer.Serialize(new { dryRun = true, executed = false, action = plan, details }, Json)
            : $"Dry run: would {plan}. Pass --yes to do it.").ConfigureAwait(false);
        return ExitCodes.Ok;
    }

    private static async Task<int> PrintAsync(CliContext context, bool json, object result, string text)
    {
        await context.Out.WriteLineAsync(json ? JsonSerializer.Serialize(result, Json) : text).ConfigureAwait(false);
        return ExitCodes.Ok;
    }

    /// <summary>Posts a comment (HTML) to the work item; the one place that writes a comment for <c>task answer --post</c>.</summary>
    internal static Task<int> PostCommentAsync(ProjectOptions options, CliContext context, ParseResult parse, int id, string html, CancellationToken ct) =>
        RunAsync(options, context, parse, async client =>
        {
            await client.AddCommentAsync(id, html, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Added a comment to work item {id}.").ConfigureAwait(false);
            return ExitCodes.Ok;
        }, ct);

    private static Task<int> RunAsync(
        ProjectOptions options, CliContext context, ParseResult parse, Func<IAzureDevOpsClient, Task<int>> action, CancellationToken ct) =>
        AzureDevOpsCommand.RunAsync(options, context, parse, requireRepository: false, async (module, _) =>
        {
            try
            {
                IAzureDevOpsClient client = context.AzureDevOpsClient ?? module.Client;
                return await action(client).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AzureDevOpsException or ArgumentException)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        }, ct);
}
