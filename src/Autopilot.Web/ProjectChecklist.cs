using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// One line of the project checklist. State is <c>done</c>, <c>open</c> or <c>skipped</c>. <paramref name="ProposalId"/> is the
/// pending Code style proposal an open Style rule item waits for.
/// </summary>
public sealed record ChecklistItem(string Id, string Title, string State, string Detail, string? Link, long? ProposalId = null);

/// <summary>The project checklist: the items, and whether it is still shown (some item is open).</summary>
public sealed record ChecklistView(bool Visible, IReadOnlyList<ChecklistItem> Items, AutoSetupRecord? AutoSetup = null);

/// <summary>
/// The checklist of what a new project still needs a person to look at. "Done" is derived from state that already
/// exists (the project config, the knowledge base proposals and files, the setup warning); only "skipped" is stored,
/// per project in the registry settings as <c>{"onboardingChecklist":{"skipped":["id"]}}</c>. The one thing stored for done
/// is <c>repoAssetsReviewed</c> next to it: a person chose to keep the agent files off.
/// The checklist stays on the project's page until no item is open.
/// </summary>
public static class ProjectChecklist
{
    public const string Conventions = "conventions";
    public const string StyleRule = "style-rule";
    public const string RepoAssetsReviewed = "repo-assets";
    public const string DoctorPasses = "doctor";

    public const string Done = "done";
    public const string Open = "open";
    public const string Skipped = "skipped";

    private const string SettingsKey = "onboardingChecklist";
    private const string ReviewedKey = "repoAssetsReviewed";

    /// <summary>The ids in the order they are shown.</summary>
    public static IReadOnlyList<string> Ids { get; } = [Conventions, StyleRule, RepoAssetsReviewed, DoctorPasses];

    public static ChecklistView Build(ProjectScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var skipped = SkippedOf(scope.Project);
        AutopilotConfig? config = null;
        string? configProblem = null;
        try
        {
            config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
            var problems = ConfigLoader.Validate(config);
            if (problems.Count > 0)
            {
                configProblem = problems[0];
            }
        }
        catch (ConfigException e)
        {
            configProblem = e.Message;
        }

        var auto = ProjectAutoSetupRunner.Read(scope.Project);
        var (styleDone, styleDetail, proposal) = StyleRuleState(scope);
        var style = Item(StyleRule, "Style rule accepted", skipped, Auto(auto, StyleRule) ?? (styleDone, styleDetail), scope.Project.Key, "knowledge");
        var items = new List<ChecklistItem>
        {
            Item(Conventions, "Conventions confirmed", skipped, Auto(auto, Conventions) ?? ConventionsState(config), scope.Project.Key, "settings"),
            // The Knowledge page shows its proposals queue first, so the link of a waiting proposal is the page itself.
            style.State == Open ? style with { ProposalId = proposal } : style,
            Item(RepoAssetsReviewed, "Repository assets reviewed", skipped, Auto(auto, RepoAssetsReviewed) ?? RepoAssetsState(scope, config), scope.Project.Key, "settings"),
            Item(DoctorPasses, "Doctor passes", skipped, DoctorState(scope, configProblem), scope.Project.Key, null),
        };
        // The summary of the auto setup stays until a person closes it, even when nothing is left to do.
        return new ChecklistView(items.Any(i => i.State == Open) || auto is { Acknowledged: false }, items, auto);
    }

    /// <summary>Skips (<paramref name="skip"/> true) or brings back one item. Other settings of the project stay.</summary>
    public static ChecklistView SetSkipped(ProjectScope scope, ProjectRegistry registry, string id, bool skip)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (!Ids.Contains(id, StringComparer.Ordinal))
        {
            throw new ArgumentException($"There is no checklist item \"{id}\". The items are: {string.Join(", ", Ids)}.");
        }

        var skipped = SkippedOf(scope.Project).ToHashSet(StringComparer.Ordinal);
        if (!(skip ? skipped.Add(id) : skipped.Remove(id)))
        {
            return Build(scope);
        }

        var settings = SettingsOf(scope.Project);
        var node = settings[SettingsKey] as JsonObject ?? [];
        if (skipped.Count == 0)
        {
            node.Remove("skipped");
        }
        else
        {
            node["skipped"] = new JsonArray([.. Ids.Where(skipped.Contains).Select(s => (JsonNode)JsonValue.Create(s)!)]);
        }

        return Build(Store(scope, registry, settings, node));
    }

    /// <summary>Records that a person looked at the agent files and kept them off. Returns the project as it is now.</summary>
    public static ProjectScope MarkRepoAssetsReviewed(ProjectScope scope, ProjectRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var settings = SettingsOf(scope.Project);
        var node = settings[SettingsKey] as JsonObject ?? [];
        node[ReviewedKey] = true;
        return Store(scope, registry, settings, node);
    }

    private static JsonObject SettingsOf(ProjectRecord project)
    {
        try
        {
            return JsonNode.Parse(project.SettingsJson) as JsonObject ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static ProjectScope Store(ProjectScope scope, ProjectRegistry registry, JsonObject settings, JsonObject node)
    {
        settings.Remove(SettingsKey);
        if (node.Count > 0)
        {
            settings[SettingsKey] = node;
        }

        var updated = registry.Update(scope.Project.Key, new ProjectUpdate(SettingsJson: settings.ToJsonString()));
        return new ProjectScope(scope.Options, updated);
    }

    /// <summary>The ids skipped for a project; unknown ids and broken settings count as none.</summary>
    public static IReadOnlyList<string> SkippedOf(ProjectRecord project)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(project.SettingsJson);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty(SettingsKey, out var node)
                && node.ValueKind == System.Text.Json.JsonValueKind.Object
                && node.TryGetProperty("skipped", out var list)
                && list.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                return [.. list.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!).Where(s => Ids.Contains(s, StringComparer.Ordinal))];
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return [];
    }

    private static ChecklistItem Item(string id, string title, IReadOnlyList<string> skipped, (bool Done, string Detail) derived, string key, string? tab)
    {
        var state = derived.Done ? Done : skipped.Contains(id) ? Skipped : Open;
        var link = state == Open && tab is not null ? $"#/p/{Uri.EscapeDataString(key)}/{tab}" : null;
        return new ChecklistItem(id, title, state, derived.Detail, link);
    }

    /// <summary>
    /// The state the auto setup decided for an item: done when it applied or kept a value on purpose, open with its reason
    /// when a person must look. Null when it made no decision for the item, so the derived state counts.
    /// </summary>
    private static (bool, string)? Auto(AutoSetupRecord? record, string id) =>
        record?.DecisionFor(id) is not { } d ? null
        : d.Outcome == AutoSetupOutcomes.NeedsPerson ? (false, $"Auto setup could not decide: {d.Reason}")
        : (true, $"Set up automatically. {d.Summary} {d.Reason}");

    private static (bool, string) ConventionsState(AutopilotConfig? config)
    {
        var set = config is not null
            && (!string.IsNullOrWhiteSpace(config.BranchTemplate)
                || !string.IsNullOrWhiteSpace(config.CommitTemplate)
                || !string.IsNullOrWhiteSpace(config.PrTitleTemplate));
        return set
            ? (true, "Branch, commit or pull request naming is set in the project settings.")
            : (false, "No naming convention is set. Confirm the branch, commit and pull request naming in Settings, or skip if the defaults are fine.");
    }

    private static (bool, string, long?) StyleRuleState(ProjectScope scope)
    {
        var target = OnboardingProposalKinds.CodeStyle.TargetPath;
        var store = new KbProposalStore(scope.Workspace, scope.Project.Key);
        bool IsStyle(KbProposal p) => string.Equals(p.TargetPath.Replace('\\', '/'), target, StringComparison.OrdinalIgnoreCase);
        var accepted = store.List(KbProposalStatus.Accepted).Any(IsStyle);
        var exists = File.Exists(Path.Combine(scope.Project.RepositoryFolder, target.Replace('/', Path.DirectorySeparatorChar)));
        if (accepted || exists)
        {
            return (true, "A code style rule is in the knowledge base.", null);
        }

        return store.List(KbProposalStatus.Pending).LastOrDefault(IsStyle) is { } waiting
            ? (false, "A Code style proposal waits for your review.", waiting.Id)
            : (false, "No code style rule yet. Analyze the repository on the Knowledge page and accept the Code style proposal, or skip.", null);
    }

    private static (bool, string) RepoAssetsState(ProjectScope scope, AutopilotConfig? config)
    {
        var folder = scope.Project.RepositoryFolder;
        if (!Directory.Exists(folder) || RepoAssetDetector.Detect(folder).Count == 0)
        {
            return (true, "The repository has no agent files to review.");
        }

        if (config is not null && config.RepoAssets != Autopilot.Core.Config.RepoAssets.None)
        {
            return (true, $"The agent may see the repository's \"{config.RepoAssets}\".");
        }

        return config is not null && SettingsOf(scope.Project)[SettingsKey] is JsonObject node && node[ReviewedKey] is JsonValue value
            && value.TryGetValue(out bool reviewed) && reviewed
            ? (true, "Reviewed: kept off.")
            : (false, "The repository has agent files that are off for the agent. Review them in Settings, or skip to keep them off.");
    }

    private static (bool, string) DoctorState(ProjectScope scope, string? configProblem)
    {
        if (configProblem is not null)
        {
            return (false, $"The project config has a problem: {configProblem}");
        }

        return SetupWarning.ActiveTask(scope.Workspace, scope.Project) is { } task
            ? (false, $"Build and test do not pass yet (task #{task}). Run \"autopilot doctor\" after it is merged.")
            : (true, "The project config is valid and no build and test warning is on.");
    }
}
