using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>
/// Knowledge kept in the project's workspace folder (<c>kb.storage</c> = workspace, ADR 0118): the entries are files under
/// <see cref="KbStorage.WorkspaceRoot"/>, saved at once, never committed or pushed. The store mirrors a repository, so the
/// writer, reader and proposal applier work on it unchanged through <see cref="StoreScope"/>.
/// </summary>
public static class KbWorkspaceStore
{
    /// <summary>The save action the page names for a project: what the Save button will do.</summary>
    public const string SaveLabelWorkspace = "Save";
    public const string SaveLabelPullRequest = "Save and open a pull request";

    /// <summary>True when the project keeps its knowledge entries in the workspace. An unreadable setting counts as the repository.</summary>
    public static bool IsActive(ProjectScope scope)
    {
        try { return KbStorage.IsWorkspace(scope.Settings.Read().Config); }
        catch (ConfigException) { return false; }
    }

    /// <summary>The scope whose "repository folder" is the workspace store.</summary>
    public static ProjectScope StoreScope(ProjectScope scope) =>
        new(scope.Options, scope.Project with { RepositoryFolder = Root(scope) });

    public static string Root(ProjectScope scope) => KbStorage.WorkspaceRoot(scope.DataFolder);

    /// <summary>What the page needs to name the save action: the storage and the words of the save button.</summary>
    public static object Describe(ProjectScope scope, bool pullRequestMode)
    {
        var workspace = IsActive(scope);
        return new
        {
            storage = workspace ? KbStorage.Workspace : KbStorage.Repository,
            saveLabel = !workspace && pullRequestMode ? SaveLabelPullRequest : SaveLabelWorkspace,
        };
    }

    /// <summary>The "update" part of a write: the files the store holds changed, nothing committed or pushed.</summary>
    public static object Outcome(ProjectScope scope) => new { mode = "workspace", files = ListFiles(scope) };

    private static IReadOnlyList<object> ListFiles(ProjectScope scope)
    {
        var root = Root(scope);
        var folder = Path.Combine(root, KnowledgeScanner.DefaultKbPath.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(folder))
        {
            return [];
        }

        return [.. Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace((char)92, (char)47))
            .Order(StringComparer.Ordinal)
            .Select(p => (object)new { path = p })];
    }

    /// <summary>
    /// Makes a change to an entry that only the repository has work in the store: its file is copied once, then the change
    /// applies to the copy, which from then on wins at that path. Nothing happens when the store has the file or the
    /// repository has none.
    /// </summary>
    public static void EnsureCopy(ProjectScope scope, string targetPath)
    {
        var store = KbProposalApplier.ResolveTarget(Root(scope), targetPath);
        if (File.Exists(store))
        {
            return;
        }

        var source = KbProposalApplier.ResolveTarget(scope.Project.RepositoryFolder, targetPath);
        if (File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(store)!);
            File.Copy(source, store);
        }
    }

    /// <summary>The folder a proposal's target is read from: the store when it holds the file, else the repository.</summary>
    public static string ReadRoot(ProjectScope scope, string targetPath)
    {
        try
        {
            return File.Exists(KbProposalApplier.ResolveTarget(Root(scope), targetPath)) ? Root(scope) : scope.Project.RepositoryFolder;
        }
        catch (KbProposalException)
        {
            return scope.Project.RepositoryFolder;
        }
    }

    /// <summary>Adds the "update" part to a write result.</summary>
    public static JsonNode WithOutcome(ProjectScope scope, JsonNode result)
    {
        var node = result as JsonObject ?? [];
        node["update"] = System.Text.Json.JsonSerializer.SerializeToNode(Outcome(scope), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        return node;
    }
}
