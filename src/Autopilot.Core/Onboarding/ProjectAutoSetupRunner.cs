using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Onboarding;

/// <summary>
/// The stored result of the last auto setup of a project: when it ran, its decisions, the values before it ran and
/// the values it left. <see cref="Acknowledged"/> is true once a person closed the summary.
/// </summary>
public sealed record AutoSetupRecord(DateTimeOffset At, IReadOnlyList<AutoSetupDecision> Decisions, AutoSetupPrevious Before, AutoSetupPrevious After, bool Acknowledged = false)
{
    public AutoSetupDecision? DecisionFor(string item) => Decisions.FirstOrDefault(d => d.Item == item);
}

/// <summary>
/// Runs <see cref="ProjectAutoSetup"/> for a registered project and keeps its record in the project's registry settings
/// as <c>{"autoSetup":{...}}</c> (other settings stay). Writes only the project config and that record; never the
/// repository. An undo puts back each value the auto setup changed, unless a person changed it since.
/// </summary>
public static class ProjectAutoSetupRunner
{
    private const string Key = "autoSetup";
    private const int MaxReadBytes = 512 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Analyzes the repository and applies what can be decided. A second run starts again from the values before the first.</summary>
    public static async Task<AutoSetupRecord> RunAsync(ProjectRegistry registry, string key, CancellationToken ct, DateTimeOffset? now = null, bool repoAssetsChosen = false)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var project = registry.Get(key) ?? throw new WorkspaceException($"There is no project \"{key}\".");
        var dataFolder = registry.Workspace.ProjectFolder(project.Key);
        var root = project.RepositoryFolder;
        var config = ConfigLoader.Load(root, dataFolder);

        if (Read(project) is { } last)
        {
            // Values the last run set and no person changed since go back first, so the analysis sees the project as it was.
            config = Restore(config, last);
        }

        var before = AutoSetupPrevious.Of(config);

        ConventionInput? history = null;
        if (Directory.Exists(root))
        {
            try
            {
                history = await ConventionGitReader.ReadAsync(root, null, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                history = null;
            }
        }

        var assets = Directory.Exists(root) ? RepoAssetDetector.Detect(root) : [];
        var result = ProjectAutoSetup.Decide(config, new AutoSetupInput(history, assets, rel => ReadText(root, rel), repoAssetsChosen, Directory.Exists(root) ? await ProjectAnalyzer.ReadGitAuthorAsync(root, ct).ConfigureAwait(false) : null));
        ConfigLoader.Save(result.Config, root, dataFolder);
        var decisions = result.Decisions;
        // An auto-accepted Code style rule that is still in the workspace store stays in the summary, with its undo.
        if (Read(project)?.DecisionFor(ProjectAutoSetup.StyleRuleItem) is { Undo: { } kept } styleDecision
            && decisions.All(d => d.Item != ProjectAutoSetup.StyleRuleItem)
            && File.Exists(Path.Combine(KbStorage.WorkspaceRoot(dataFolder), kept.File.Replace('/', Path.DirectorySeparatorChar))))
        {
            decisions = [.. decisions, styleDecision];
        }

        var record = new AutoSetupRecord(now ?? TimeProvider.System.GetUtcNow(), decisions, before, AutoSetupPrevious.Of(result.Config));
        Store(registry, project, record);
        return record;
    }

    /// <summary>The last auto setup of a project, or null when it never ran (or its record cannot be read).</summary>
    public static AutoSetupRecord? Read(ProjectRecord project)
    {
        ArgumentNullException.ThrowIfNull(project);
        try
        {
            var settings = JsonNode.Parse(project.SettingsJson) as JsonObject;
            return settings?[Key] is JsonObject node ? node.Deserialize<AutoSetupRecord>(Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Puts back the values the auto setup changed (each one a person has not changed since) and removes the record.</summary>
    public static AutoSetupRecord Undo(ProjectRegistry registry, string key)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var project = registry.Get(key) ?? throw new WorkspaceException($"There is no project \"{key}\".");
        var record = Read(project) ?? throw new WorkspaceException($"Project \"{key}\" has no auto setup to undo.");
        var dataFolder = registry.Workspace.ProjectFolder(project.Key);
        var config = ConfigLoader.Load(project.RepositoryFolder, dataFolder);
        ConfigLoader.Save(Restore(config, record), project.RepositoryFolder, dataFolder);
        // A knowledge entry the auto setup accepted into the workspace store goes while nobody has edited it (ADR 0119).
        foreach (var undo in record.Decisions.Select(d => d.Undo).OfType<AutoSetupUndo>())
        {
            StyleRuleAutoAccept.Undo(new KbProposalStore(registry.Workspace, project.Key), KbStorage.WorkspaceRoot(dataFolder), undo);
        }

        Store(registry, project, null);
        return record;
    }

    /// <summary>
    /// Stores one decision in the project's auto setup record, replacing the decision for the same item. Without a record
    /// one is made from the current config, so an undo changes nothing but this decision.
    /// </summary>
    public static AutoSetupRecord RecordDecision(ProjectRegistry registry, string key, AutoSetupDecision decision, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(decision);
        var project = registry.Get(key) ?? throw new WorkspaceException($"There is no project \"{key}\".");
        var record = Read(project);
        if (record is null)
        {
            var values = AutoSetupPrevious.Of(ConfigLoader.Load(project.RepositoryFolder, registry.Workspace.ProjectFolder(project.Key)));
            record = new AutoSetupRecord(now ?? TimeProvider.System.GetUtcNow(), [], values, values);
        }

        record = record with { Decisions = [.. record.Decisions.Where(d => d.Item != decision.Item), decision], Acknowledged = false };
        Store(registry, project, record);
        return record;
    }

    /// <summary>Marks the summary read: the checklist no longer shows it for its own sake.</summary>
    public static AutoSetupRecord Acknowledge(ProjectRegistry registry, string key)
    {
        ArgumentNullException.ThrowIfNull(registry);
        var project = registry.Get(key) ?? throw new WorkspaceException($"There is no project \"{key}\".");
        var record = (Read(project) ?? throw new WorkspaceException($"Project \"{key}\" has no auto setup.")) with { Acknowledged = true };
        Store(registry, project, record);
        return record;
    }

    /// <summary>Each value the record changed and that still has the value it left goes back to the value before.</summary>
    public static AutopilotConfig Restore(AutopilotConfig config, AutoSetupRecord record)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(record);
        var (b, a) = (record.Before, record.After);
        return config with
        {
            BranchTemplate = Back(config.BranchTemplate, b.BranchTemplate, a.BranchTemplate),
            CommitTemplate = Back(config.CommitTemplate, b.CommitTemplate, a.CommitTemplate),
            PrTitleTemplate = Back(config.PrTitleTemplate, b.PrTitleTemplate, a.PrTitleTemplate),
            RepoAssets = Back(config.RepoAssets, b.RepoAssets, a.RepoAssets) ?? RepoAssets.None,
            Identity = AutoSetupPrevious.Unpack(Back(AutoSetupPrevious.Pack(config.Identity), b.Identity, a.Identity)),
        };
    }

    private static string? Back(string? current, string? before, string? after) =>
        string.Equals(before, after, StringComparison.Ordinal) || !string.Equals(current, after, StringComparison.Ordinal) ? current : before;

    private static void Store(ProjectRegistry registry, ProjectRecord project, AutoSetupRecord? record)
    {
        JsonObject settings;
        try
        {
            settings = JsonNode.Parse(project.SettingsJson) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            settings = [];
        }

        if (record is null)
        {
            settings.Remove(Key);
        }
        else
        {
            settings[Key] = JsonSerializer.SerializeToNode(record, Json);
        }

        registry.Update(project.Key, new ProjectUpdate(SettingsJson: settings.ToJsonString()));
    }

    private static string? ReadText(string root, string rel)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(root, rel));
            if (!path.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) || !File.Exists(path) || new FileInfo(path).Length > MaxReadBytes)
            {
                return null;
            }

            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
