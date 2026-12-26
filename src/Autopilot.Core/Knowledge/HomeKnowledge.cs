using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Config;

namespace Autopilot.Core.Knowledge;

/// <summary>What <see cref="HomeKnowledge.Load"/> found: the entries, a content hash and a warning for a folder it could not read.</summary>
public sealed record HomeKnowledgeResult(IReadOnlyList<KbEntry> Entries, string Hash, string? Warning)
{
    public static HomeKnowledgeResult None { get; } = new([], string.Empty, null);
}

/// <summary>
/// The workspace home folder (ADR 0129): <c>home/</c> inside the Autopilot workspace folder (by default <c>~/.autopilot/home/</c>),
/// read-only context shared by every project. It is read after the project's own knowledge; a project entry at the same
/// path wins; a project opts out with <c>"home": false</c>. Only its index file (<c>AGENTS.md</c>, else <c>CLAUDE.md</c>) and
/// the <c>knowledge/</c> folder inside it are read, nothing else.
/// </summary>
public static class HomeKnowledge
{
    public const string FolderName = "home";

    /// <summary>The path prefix of every home entry, so the agent and kb_read can tell it from a project entry.</summary>
    public const string PathPrefix = "home/";

    /// <summary>The knowledge folder inside the home folder (same layout as the project's: rules/, skills/, glossary/, context/).</summary>
    public const string KnowledgeFolder = "knowledge";

    public static readonly string[] IndexFiles = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>The default home folder: <c>home</c> in the workspace root (<c>AUTOPILOT_WORKSPACE</c>, else <c>~/.autopilot</c>).</summary>
    public static string Folder => Path.Combine(Workspace.Workspace.ResolveRoot(null), FolderName);

    /// <summary>Whether a project reads the home folder: true unless its settings say <c>"home": false</c>.</summary>
    public static bool Resolve(AutopilotConfig? config) => config?.Home ?? true;

    /// <summary>
    /// The home entries, with a <c>home/</c> path prefix. A missing folder, or <paramref name="enabled"/> false, gives none.
    /// An unreadable folder never throws: it gives none and a warning.
    /// </summary>
    public static HomeKnowledgeResult Load(bool enabled = true, string? folder = null)
    {
        if (!enabled)
        {
            return HomeKnowledgeResult.None;
        }

        string root;
        try
        {
            root = Path.GetFullPath(folder ?? Folder);
            if (!Directory.Exists(root))
            {
                return HomeKnowledgeResult.None;
            }

            if (KnowledgeScanner.IsLink(root))
            {
                return new HomeKnowledgeResult([], string.Empty, $"The home folder {root} is a link and was skipped.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HomeKnowledgeResult([], string.Empty, $"The home folder could not be read: {ex.Message}");
        }

        try
        {
            var entries = new List<KbEntry>();
            foreach (var name in IndexFiles)
            {
                var file = Path.Combine(root, name);
                if (!File.Exists(file) || KnowledgeScanner.IsLink(file))
                {
                    continue;
                }

                var entry = FrontMatter.Parse(PathPrefix + name, File.ReadAllText(file), "context");
                entries.Add(entry with { Kind = string.IsNullOrWhiteSpace(entry.Kind) ? "context" : entry.Kind, Always = true });
                break;
            }

            var scan = KnowledgeScanner.Scan(root, KnowledgeFolder);
            var prefix = KnowledgeFolder + "/";
            foreach (var entry in scan.Entries.Where(e => e.Path.StartsWith(prefix, StringComparison.Ordinal)))
            {
                entries.Add(entry with { Path = PathPrefix + entry.Path[prefix.Length..] });
            }

            return new HomeKnowledgeResult(entries, Hash(entries), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HomeKnowledgeResult([], string.Empty, $"The home folder {root} could not be read: {ex.Message}");
        }
    }

    /// <summary>True for an entry that came from the home folder.</summary>
    public static bool IsHome(KbEntry entry) => entry.Path.StartsWith(PathPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The path an entry is compared by when a project entry overrides a home entry: a home entry without its prefix, a project
    /// entry without its knowledge folder, so <c>docs/knowledge/rules/x.md</c> overrides <c>home/rules/x.md</c>.
    /// </summary>
    public static string OverrideKey(string path)
    {
        if (path.StartsWith(PathPrefix, StringComparison.Ordinal))
        {
            return path[PathPrefix.Length..];
        }

        if (path.StartsWith(FolderKnowledge.PathPrefix, StringComparison.Ordinal))
        {
            return path[FolderKnowledge.PathPrefix.Length..];
        }

        var kb = KnowledgeScanner.DefaultKbPath + "/";
        return path.StartsWith(kb, StringComparison.Ordinal) ? path[kb.Length..] : path;
    }

    /// <summary>A short hash (12 hex characters) of the path and text of the given entries, in path order.</summary>
    public static string Hash(IEnumerable<KbEntry> entries)
    {
        var text = new StringBuilder();
        foreach (var entry in entries.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            text.Append(entry.Path).Append('\0').Append(entry.Body.Replace("\r\n", "\n", StringComparison.Ordinal)).Append('\0');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..12].ToLowerInvariant();
    }

    /// <summary>
    /// The entries to add after the project's: the home entries whose override key no project entry has. Project entries stay
    /// first, so the prompt budget counts them first.
    /// </summary>
    public static IEnumerable<KbEntry> Overlay(IReadOnlyList<KbEntry> project, IEnumerable<KbEntry> home)
    {
        var taken = project.Select(e => OverrideKey(e.Path)).ToHashSet(StringComparer.Ordinal);
        return home.Where(e => !taken.Contains(OverrideKey(e.Path)));
    }
}
