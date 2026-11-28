using System.CommandLine;
using System.Text.Json;
using Autopilot.AzureDevOps;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>ado branch list|create|delete</c>. Writes need <c>--yes</c>. Delete refuses protected branches
/// (the default branch, a branch with a policy, any branch outside <c>autopilot/</c>) unless
/// <c>--force-name</c> repeats the branch name exactly.
/// </summary>
public static class AzureDevOpsBranchCommand
{
    internal const string AgentPrefix = "autopilot/";
    private const string HeadsPrefix = "refs/heads/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Command Create(ProjectOptions options, CliContext context)
    {
        var json = new Option<bool>("--json") { Description = "Print JSON." };
        var yes = new Option<bool>("--yes") { Description = "Confirm the change. Required for create and delete." };

        var prefix = new Argument<string?>("prefix") { Description = "Only branches whose name starts with this.", Arity = ArgumentArity.ZeroOrOne };
        var list = new Command("list", "List the branches of the repository.") { prefix, json };
        list.SetAction((parse, ct) => RunAsync(options, context, parse, async (module, repo) =>
        {
            var branches = await module.Client.ListBranchesAsync(repo, Strip(parse.GetValue(prefix)), ct).ConfigureAwait(false);
            if (parse.GetValue(json))
            {
                await context.Out.WriteLineAsync(JsonSerializer.Serialize(branches.Select(b => new { b.Name, b.ObjectId }), Json)).ConfigureAwait(false);
            }
            else
            {
                foreach (var branch in branches)
                {
                    await context.Out.WriteLineAsync($"{branch.ObjectId,-40} {branch.Name}").ConfigureAwait(false);
                }
            }

            return ExitCodes.Ok;
        }, ct, needsYes: null));

        var createName = new Argument<string>("name") { Description = "The new branch name." };
        var from = new Option<string?>("--from") { Description = "Create it from this branch instead of the default branch." };
        var create = new Command("create", "Create a branch from the default branch head (or --from).") { createName, from, yes, json };
        create.SetAction((parse, ct) => RunAsync(options, context, parse, async (module, repo) =>
        {
            var name = Strip(parse.GetValue(createName))!;
            var source = Strip(parse.GetValue(from));
            if (source is null)
            {
                var repository = await module.Client.GetRepositoryAsync(module.Settings.Repository!, ct).ConfigureAwait(false);
                source = Strip(repository.DefaultBranch);
                if (source is null)
                {
                    throw new AzureDevOpsException("The repository has no default branch. Pass --from <branch>.", null);
                }
            }

            var head = await FindAsync(module, repo, source, ct).ConfigureAwait(false)
                ?? throw new AzureDevOpsException($"The branch {source} does not exist.", null);
            var change = await module.Client.CreateBranchAsync(repo, name, head.ObjectId, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(parse.GetValue(json)
                ? JsonSerializer.Serialize(new { name, objectId = head.ObjectId, from = source, created = true }, Json)
                : $"Created {change.Name} from {source} ({head.ObjectId}).").ConfigureAwait(false);
            return ExitCodes.Ok;
        }, ct, needsYes: yes));

        var deleteName = new Argument<string>("name") { Description = "The branch to delete." };
        var force = new Option<string?>("--force-name") { Description = "Needed to delete a protected branch: repeat the branch name exactly." };
        var delete = new Command("delete", "Delete a branch. Protected branches need --force-name.") { deleteName, force, yes, json };
        delete.SetAction((parse, ct) => RunAsync(options, context, parse, async (module, repo) =>
        {
            var name = Strip(parse.GetValue(deleteName))!;
            var branch = await FindAsync(module, repo, name, ct).ConfigureAwait(false)
                ?? throw new AzureDevOpsException($"The branch {name} does not exist.", null);

            var reason = await ProtectionReasonAsync(module, repo, name, ct).ConfigureAwait(false);
            var forced = false;
            if (reason is not null)
            {
                if (!string.Equals(parse.GetValue(force), name, StringComparison.Ordinal))
                {
                    await context.Error.WriteLineAsync($"Refusing to delete {name}: {reason}. To delete it anyway, pass --force-name {name}.").ConfigureAwait(false);
                    return ExitCodes.Failure;
                }

                forced = true;
            }

            await module.Client.DeleteBranchAsync(repo, name, branch.ObjectId, ct).ConfigureAwait(false);
            await context.Out.WriteLineAsync(parse.GetValue(json)
                ? JsonSerializer.Serialize(new { name, objectId = branch.ObjectId, deleted = true, forced }, Json)
                : $"Deleted {name} ({branch.ObjectId}).").ConfigureAwait(false);
            return ExitCodes.Ok;
        }, ct, needsYes: yes));

        return new Command("branch", "Azure DevOps branches: list, create, delete (with protection).") { list, create, delete };
    }

    /// <summary>Why the branch must not be deleted without <c>--force-name</c>, or null when it is not protected.</summary>
    private static async Task<string?> ProtectionReasonAsync(AzureDevOpsModule module, string repo, string name, CancellationToken ct)
    {
        var repository = await module.Client.GetRepositoryAsync(module.Settings.Repository!, ct).ConfigureAwait(false);
        if (string.Equals(Strip(repository.DefaultBranch), name, StringComparison.Ordinal))
        {
            return "it is the default branch of the repository";
        }

        var policies = await module.Client.GetBranchPoliciesAsync(repo, HeadsPrefix + name, null, ct).ConfigureAwait(false);
        if (policies.Any(p => !p.IsDeleted))
        {
            return "it has a branch policy";
        }

        if (!name.StartsWith(AgentPrefix, StringComparison.Ordinal))
        {
            return $"its name does not start with {AgentPrefix}";
        }

        return null;
    }

    private static async Task<AdoBranch?> FindAsync(AzureDevOpsModule module, string repo, string name, CancellationToken ct) =>
        (await module.Client.ListBranchesAsync(repo, name, ct).ConfigureAwait(false))
            .FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.Ordinal));

    private static string? Strip(string? name)
    {
        if (name is null)
        {
            return null;
        }

        name = name.Trim();
        if (name.StartsWith(HeadsPrefix, StringComparison.Ordinal))
        {
            name = name[HeadsPrefix.Length..];
        }

        return name.Length == 0 ? null : name;
    }

    private static async Task<int> RunAsync(
        ProjectOptions options, CliContext context, ParseResult parse, Func<AzureDevOpsModule, string, Task<int>> action, CancellationToken ct, Option<bool>? needsYes)
    {
        if (needsYes is not null && !parse.GetValue(needsYes))
        {
            await context.Error.WriteLineAsync("This changes branches in Azure DevOps. Pass --yes to confirm.").ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        return await AzureDevOpsCommand.RunAsync(options, context, parse, requireRepository: true, async (module, _) =>
        {
            try
            {
                var repository = await module.Client.GetRepositoryAsync(module.Settings.Repository!, ct).ConfigureAwait(false);
                return await action(module, repository.Id).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AzureDevOpsException or AzureDevOpsAuthException or ArgumentException)
            {
                await context.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
                return ExitCodes.Failure;
            }
        }, ct).ConfigureAwait(false);
    }
}
