using System.CommandLine;
using System.Text.Json;
using Autopilot.AzureDevOps;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>ado pr create|update|retarget|abandon|list|show</c>. Every write command prints what it will do and only
/// does it with <c>--yes</c>; without it the command is a dry run (exit code 0, no write call).
/// <c>update</c> only changes the state (draft or ready); it has no title or description option.
/// </summary>
public static class AzureDevOpsPullRequestCommand
{
    private const string HeadsPrefix = "refs/heads/";

    private static readonly JsonSerializerOptions Json = Autopilot.Core.SharedFormats.IndentedWebJson;

    public static Command Create(ProjectOptions options, CliContext context)
    {
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var yes = new Option<bool>("--yes") { Description = "Do the change. Without it the command only prints what it would do." };

        // create
        var source = new Option<string>("--source") { Description = "The branch with the changes.", Required = true };
        var target = new Option<string?>("--target") { Description = "The branch to merge into. Default: the default branch of the repository." };
        var title = new Option<string>("--title") { Description = "The pull request title.", Required = true };
        var description = new Option<string?>("--description") { Description = "The pull request description." };
        var workItem = new Option<string?>("--work-item") { Description = "A work item id to link." };
        var create = new Command("create", "Create a draft pull request.") { source, target, title, description, workItem, yes, json };
        create.SetAction((parse, ct) => RunAsync(options, context, parse, async (client, repo) =>
        {
            var sourceBranch = Strip(parse.GetValue(source))!;
            var targetBranch = Strip(parse.GetValue(target));
            var titleText = parse.GetValue(title)!;

            // ADR 0323: a title or description with a secret is refused before any request is sent, also in a dry run.
            Autopilot.Core.PullRequests.PublishedText.Ensure("pull request title", titleText);
            Autopilot.Core.PullRequests.PublishedText.Ensure("pull request description", parse.GetValue(description));
            var plan = $"create a draft pull request \"{titleText}\" from {sourceBranch} into {targetBranch ?? "the default branch"}";
            if (!parse.GetValue(yes))
            {
                return await DryRunAsync(context, parse.GetValue(json), plan, new { sourceBranch, targetBranch, title = titleText }).ConfigureAwait(false);
            }

            if (targetBranch is null)
            {
                var repository = await client.GetRepositoryAsync(repo, ct).ConfigureAwait(false);
                targetBranch = Strip(repository.DefaultBranch)
                    ?? throw new AzureDevOpsException("The repository has no default branch. Pass --target <branch>.", null);
            }

            var created = await client.CreateDraftPullRequestAsync(
                await RepositoryIdAsync(client, repo, ct).ConfigureAwait(false),
                new PullRequestCreate(sourceBranch, targetBranch, titleText, parse.GetValue(description) ?? string.Empty, parse.GetValue(workItem)), ct).ConfigureAwait(false);
            return await PrintAsync(context, parse.GetValue(json), new { executed = true, pullRequest = created }, $"Created {Describe(created)}.").ConfigureAwait(false);
        }, ct));

        // update
        var updateId = new Argument<int>("id") { Description = "The pull request id." };
        var state = new Option<string>("--state") { Description = "Set the state: draft or ready.", Required = true };
        var update = new Command("update", "Change the state of a pull request (draft or ready).") { updateId, state, yes, json };
        update.SetAction((parse, ct) => RunAsync(options, context, parse, async (client, repo) =>
        {
            var id = parse.GetValue(updateId);
            var wanted = parse.GetValue(state)!.Trim().ToLowerInvariant();
            if (wanted is not ("draft" or "ready"))
            {
                throw new ArgumentException("--state must be draft or ready.");
            }

            var plan = $"set pull request {id} to {wanted}";
            if (!parse.GetValue(yes))
            {
                return await DryRunAsync(context, parse.GetValue(json), plan, new { id, state = wanted }).ConfigureAwait(false);
            }

            var change = await client.SetPullRequestDraftAsync(await RepositoryIdAsync(client, repo, ct).ConfigureAwait(false), id, wanted == "draft", ct).ConfigureAwait(false);
            return await PrintAsync(context, parse.GetValue(json), new { executed = true, change }, $"Updated {Describe(change.PullRequest)} to {wanted}.").ConfigureAwait(false);
        }, ct));

        // retarget
        var retargetId = new Argument<int>("id") { Description = "The pull request id." };
        var newTarget = new Argument<string>("target") { Description = "The new target branch." };
        var retarget = new Command("retarget", "Change the target branch of a pull request.") { retargetId, newTarget, yes, json };
        retarget.SetAction((parse, ct) => RunAsync(options, context, parse, async (client, repo) =>
        {
            var id = parse.GetValue(retargetId);
            var branch = Strip(parse.GetValue(newTarget))
                ?? throw new ArgumentException("The target branch must not be empty.");
            var plan = $"change the target branch of pull request {id} to {branch}";
            if (!parse.GetValue(yes))
            {
                return await DryRunAsync(context, parse.GetValue(json), plan, new { id, targetBranch = branch }).ConfigureAwait(false);
            }

            var change = await client.UpdatePullRequestTargetBranchAsync(await RepositoryIdAsync(client, repo, ct).ConfigureAwait(false), id, branch, ct).ConfigureAwait(false);
            return await PrintAsync(context, parse.GetValue(json), new { executed = true, change }, $"Retargeted {Describe(change.PullRequest)} to {branch}.").ConfigureAwait(false);
        }, ct));

        // abandon
        var abandonId = new Argument<int>("id") { Description = "The pull request id." };
        var abandon = new Command("abandon", "Abandon a pull request.") { abandonId, yes, json };
        abandon.SetAction((parse, ct) => RunAsync(options, context, parse, async (client, repo) =>
        {
            var id = parse.GetValue(abandonId);
            if (!parse.GetValue(yes))
            {
                return await DryRunAsync(context, parse.GetValue(json), $"abandon pull request {id}", new { id }).ConfigureAwait(false);
            }

            var change = await client.AbandonPullRequestAsync(await RepositoryIdAsync(client, repo, ct).ConfigureAwait(false), id, ct).ConfigureAwait(false);
            return await PrintAsync(context, parse.GetValue(json), new { executed = true, change }, $"Abandoned {Describe(change.PullRequest)}.").ConfigureAwait(false);
        }, ct));

        // list
        var status = new Option<string?>("--status") { Description = "active, abandoned, completed or all. Default: active." };
        var top = new Option<int?>("--top") { Description = "At most this many pull requests." };
        var list = new Command("list", "List pull requests.") { status, top, json };
        list.SetAction((parse, ct) => RunAsync(options, context, parse, async (client, repo) =>
        {
            var query = new PullRequestQuery(null, parse.GetValue(status), parse.GetValue(top) ?? AzureDevOpsClient.DefaultTop);
            var pulls = await client.ListPullRequestsAsync(await RepositoryIdAsync(client, repo, ct).ConfigureAwait(false), query, ct).ConfigureAwait(false);
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(pulls, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            foreach (var pull in pulls)
            {
                await context.Out.WriteLineAsync($"{pull.PullRequestId,7}  {StateOf(pull),-10} {pull.SourceBranch} -> {pull.TargetBranch}  {pull.Title}").ConfigureAwait(false);
            }

            if (pulls.Count == 0)
            {
                await context.Out.WriteLineAsync("no pull requests").ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        }, ct));

        // show
        var showId = new Argument<int>("id") { Description = "The pull request id." };
        var show = new Command("show", "Show one pull request.") { showId, json };
        show.SetAction((parse, ct) => RunAsync(options, context, parse, async (client, repo) =>
        {
            var pull = await client.GetPullRequestAsync(await RepositoryIdAsync(client, repo, ct).ConfigureAwait(false), parse.GetValue(showId), ct).ConfigureAwait(false);
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(pull, Json)).ConfigureAwait(false);
                return ExitCodes.Ok;
            }

            await context.Out.WriteLineAsync($"Pull request {pull.PullRequestId}: {pull.Title}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"State:  {StateOf(pull)}").ConfigureAwait(false);
            await context.Out.WriteLineAsync($"Branch: {pull.SourceBranch} -> {pull.TargetBranch}").ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(pull.WebUrl))
            {
                await context.Out.WriteLineAsync($"Url:    {pull.WebUrl}").ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(pull.Description))
            {
                await context.Out.WriteLineAsync().ConfigureAwait(false);
                await context.Out.WriteLineAsync(pull.Description).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        }, ct));

        return new Command("pr", "Azure DevOps pull requests: create, update, retarget, abandon, list, show. Writes need --yes.") { create, update, retarget, abandon, list, show };
    }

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

    private static string StateOf(AdoPullRequest pull) =>
        pull.IsDraft && !string.Equals(pull.Status, "abandoned", StringComparison.OrdinalIgnoreCase) ? "draft" : pull.Status ?? "unknown";

    private static string Describe(AdoPullRequest pull) => $"pull request {pull.PullRequestId}{(string.IsNullOrWhiteSpace(pull.Title) ? string.Empty : $" \"{pull.Title}\"")}";

    private static string? Strip(string? name)
    {
        name = name?.Trim();
        if (name is not null && name.StartsWith(HeadsPrefix, StringComparison.Ordinal))
        {
            name = name[HeadsPrefix.Length..];
        }

        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>The repository id for a repository name. The name is passed along as the "repo" value of the action.</summary>
    private static async Task<string> RepositoryIdAsync(IAzureDevOpsClient client, string repo, CancellationToken ct) =>
        (await client.GetRepositoryAsync(repo, ct).ConfigureAwait(false)).Id;

    private static Task<int> RunAsync(
        ProjectOptions options, CliContext context, ParseResult parse, Func<IAzureDevOpsClient, string, Task<int>> action, CancellationToken ct) =>
        AzureDevOpsCommand.RunAsync(options, context, parse, requireRepository: true, async (module, _) =>
        {
            try
            {
                IAzureDevOpsClient client = context.AzureDevOpsClient ?? module.Client;
                return await action(client, module.Settings.Repository!).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Any other failure (HTTP, timeout, bad input) is still a failed command with a message.
                await context.Error.WriteLineAsync(string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        }, ct);
}
