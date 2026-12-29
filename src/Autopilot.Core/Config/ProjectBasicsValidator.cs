namespace Autopilot.Core.Config;

/// <summary>Checks of the project's basic settings: related projects, git names, commands, paths, naming and releases.</summary>
internal static class ProjectBasicsValidator
{
    public static void Related(AutopilotConfig config, string? ownKey, IReadOnlyCollection<string>? knownProjects, List<string> problems)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var related in config.Related ?? [])
        {
            var key = related?.Project?.Trim() ?? string.Empty;
            if (key.Length == 0)
            {
                problems.Add("related has an entry without a \"project\". Name a project of this workspace, for example { \"project\": \"backend\", \"why\": \"its API contracts\" }.");
            }
            else if (ownKey is not null && string.Equals(key, ownKey, StringComparison.Ordinal))
            {
                problems.Add($"related names the project itself (\"{key}\"). Name another project.");
            }
            else if (!seen.Add(key))
            {
                problems.Add($"related names \"{key}\" more than once. Keep one entry per project.");
            }
            else if (knownProjects is not null && !knownProjects.Contains(key, StringComparer.Ordinal))
            {
                problems.Add($"related names \"{key}\", which is not a project of this workspace. Run 'autopilot project list' for the keys.");
            }
        }
    }

    /// <summary>Remote, branches, commands and the folders the agent may change.</summary>
    public static void Git(AutopilotConfig config, List<string> problems)
    {
        if (config.RemoteSetting is not null && string.IsNullOrWhiteSpace(config.RemoteSetting) || config.Remote.StartsWith('-'))
        {
            problems.Add("remote must be the name of a git remote, for example \"origin\".");
        }

        if (string.IsNullOrWhiteSpace(config.BaseBranch))
        {
            problems.Add("baseBranch is empty. Set it to the branch agent work starts from, for example \"main\".");
        }

        if (string.IsNullOrWhiteSpace(config.BranchPrefix))
        {
            problems.Add("branchPrefix is empty. Use something like \"autopilot/\" so agent branches are easy to spot.");
        }

        Commands(config, problems);

        var writable = config.WritablePaths?.Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? [];
        if (writable.Count == 0)
        {
            problems.Add("writablePaths is empty. Fill in the folders the agent may change, as glob patterns relative to the project root, for example \"src/MyApp/**\" and \"tests/MyApp.Tests/**\". Keep it to source and test folders.");
        }

        foreach (var pattern in writable.Where(ConfigLoader.TargetsAutopilotFolder))
        {
            problems.Add($"writablePaths entry \"{pattern}\" points into .autopilot/. The agent may never change its own settings; remove it.");
        }
    }

    private static void Commands(AutopilotConfig config, List<string> problems)
    {
        if (config.Commands is null)
        {
            problems.Add("commands is missing. Add \"commands\": { \"build\": \"...\", \"test\": \"...\" }.");
            return;
        }

        if (string.IsNullOrWhiteSpace(config.Commands.Build))
        {
            problems.Add("commands.build is empty. Set the command that builds the project, for example \"dotnet build\".");
        }

        if (string.IsNullOrWhiteSpace(config.Commands.Test))
        {
            problems.Add("commands.test is empty. Set the command that runs the tests, for example \"dotnet test\".");
        }
    }

    /// <summary>Context paths, merge, auto-queue and the agent identity.</summary>
    public static void Policy(AutopilotConfig config, List<string> problems)
    {
        foreach (var problem in (config.Context ?? []).Select(ContextPaths.Problem).OfType<string>())
        {
            problems.Add(problem);
        }

        if (!string.Equals(config.Merge?.By, MergeConfig.Human, StringComparison.Ordinal))
        {
            problems.Add($"merge.by is \"{config.Merge?.By}\". The only value is \"{MergeConfig.Human}\": a person always merges.");
        }

        if (config.AutoQueue is null)
        {
            problems.Add("autoQueue is missing. Remove the \"autoQueue\" key to use the defaults, or fill in enabled and maxRisk.");
        }

        if (config.Identity is { } identity)
        {
            if (string.IsNullOrWhiteSpace(identity.Name) || identity.Name.Length > 100 || identity.Name.Any(char.IsControl))
            {
                problems.Add("identity.name must be a short name such as \"Autopilot\".");
            }

            if (string.IsNullOrWhiteSpace(identity.Email) || identity.Email.Length > 200 || identity.Email.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !identity.Email.Contains('@', StringComparison.Ordinal))
            {
                problems.Add("identity.email must be an address such as \"autopilot@localhost\", with no spaces.");
            }
        }
    }

    /// <summary>Commit style, pipeline, naming templates, target branch, releases and the ADR folder.</summary>
    public static void Naming(AutopilotConfig config, List<string> problems)
    {
        if (!CommitStyles.All.Contains(config.CommitStyle ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"commitStyle is \"{config.CommitStyle}\". Use one of: {string.Join(", ", CommitStyles.All)}.");
        }

        if (Autopilot.Core.Pipeline.PipelineRegistry.Find(config.Pipeline) is null)
        {
            problems.Add($"pipeline is \"{config.Pipeline}\". Use one of: {string.Join(", ", Autopilot.Core.Pipeline.PipelineRegistry.Ids)}, or remove it to use \"{Autopilot.Core.Pipeline.PipelineRegistry.DefaultId}\".");
        }

        problems.AddRange(Autopilot.Core.Git.NamingTemplates.Validate("branchTemplate", config.BranchTemplate, requireId: true));
        problems.AddRange(Autopilot.Core.Git.NamingTemplates.Validate("commitTemplate", config.CommitTemplate, requireId: false));
        problems.AddRange(Autopilot.Core.Git.NamingTemplates.Validate("prTitleTemplate", config.PrTitleTemplate, requireId: false));

        if (config.TargetBranchTemplate is not null
            && (string.IsNullOrWhiteSpace(config.TargetBranchTemplate)
                || !Autopilot.Core.Git.TargetBranchResolver.HasWildcardOrPlaceholder(config.TargetBranchTemplate)))
        {
            problems.Add($"targetBranchTemplate is \"{config.TargetBranchTemplate}\". It needs a wildcard (*) or a placeholder such as {{major}} or {{minor}}, for example \"release/release-{{major}}.{{minor}}.*\". Remove it to take no target from the task.");
        }

        problems.AddRange(ReleaseCatalog.Validate(config.Releases));
        AdrPath(config.Adr?.Path, problems);
    }

    private static void AdrPath(string? path, List<string> problems)
    {
        var slashed = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (slashed.Length == 0 || Path.IsPathRooted(slashed) || slashed.StartsWith('/') || slashed.Contains(':')
            || slashed.Split('/').Any(part => part is ".." or "."))
        {
            problems.Add($"adr.path is \"{path}\". Use a folder inside the project, for example \"docs/adr\".");
        }
    }
}
