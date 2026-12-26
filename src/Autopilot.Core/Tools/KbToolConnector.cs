using System.Text;
using System.Text.Json.Nodes;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Tools;

/// <summary>
/// Offers the knowledge base to agents: kb_search, kb_read and kb_list (read), kb_propose (write).
/// Agents never write knowledge base files; kb_propose only stores a pending proposal.
/// </summary>
public sealed class KbToolConnector(
    string projectRoot,
    string? kbPath,
    string indexDbPath,
    KbProposalStore proposals,
    string sourceTaskId,
    int maxReadChars = KbToolConnector.DefaultMaxReadChars,
    string repoAssets = Config.RepoAssets.None,
    string? workspaceRoot = null,
    IReadOnlyList<string>? repoAssetFiles = null,
    bool homeEnabled = true,
    string? homeFolder = null,
    string? knowledgeFolder = null) : IToolConnector
{
    public const int DefaultMaxReadChars = 20_000;
    public const int MaxSearchLimit = 50;

    public string Name => "kb";

    /// <summary>
    /// The connector for a project, with the project's <c>repoAssets</c> setting, so kb_read finds the repository's
    /// own skills by name when the project opted in to them. Hosts that offer the kb tools to agents use this.
    /// </summary>
    public static KbToolConnector ForProject(string projectRoot, Config.AutopilotConfig config, string indexDbPath, KbProposalStore proposals, string sourceTaskId, string? dataFolder = null, string? homeFolder = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new KbToolConnector(projectRoot, kbPath: null, indexDbPath, proposals, sourceTaskId, DefaultMaxReadChars, config.RepoAssets ?? Config.RepoAssets.None,
            Config.KbStorage.RootFor(config, dataFolder), config.RepoAssetFiles, HomeKnowledge.Resolve(config), homeFolder, config.Kb?.Folder);
    }

    /// <summary>
    /// The entries of the person's knowledge folder (ADR 0273) that no project entry overrides, then the home entries that neither
    /// overrides. Empty files are never in them. Read from disk on every call, so a change shows at once; read-only.
    /// </summary>
    private IReadOnlyList<KbEntry> ExtraEntries(IReadOnlyList<KbEntry> project)
    {
        var folder = FolderKnowledge.IsSet(knowledgeFolder) ? FolderKnowledge.Overlay(project, FolderKnowledge.Load(knowledgeFolder).Entries).ToList() : [];
        return [.. folder, .. HomeEntries([.. project, .. folder])];
    }

    /// <summary>
    /// The home entries (ADR 0129) the project does not override, under their <c>home/</c> prefix; none when the project opted out.
    /// Read from disk on every call, so a change shows at once. They are read-only: nothing here writes to the home folder.
    /// </summary>
    private IReadOnlyList<KbEntry> HomeEntries(IReadOnlyList<KbEntry> project) =>
        homeEnabled ? HomeKnowledge.Overlay(project, HomeKnowledge.Load(true, homeFolder).Entries).ToList() : [];

    // The folder that holds the file of a project-relative path: the workspace store when it has the file (it wins), else the repository.
    private string HostOf(string root, string relative) =>
        !string.IsNullOrWhiteSpace(workspaceRoot) && KnowledgeScanner.Resolve(Path.GetFullPath(workspaceRoot), relative) is { } f && File.Exists(f) && !KnowledgeScanner.IsLink(f)
            ? Path.GetFullPath(workspaceRoot)
            : root;

    public void Register(ToolRegistry registry)
    {
        registry.Add(new ToolDefinition(
            "kb_search", "Search the project knowledge base. Do this before asking a question or guessing a convention.",
            Schema("""{"type":"object","properties":{"query":{"type":"string"},"kind":{"type":"string"},"tag":{"type":"string"},"limit":{"type":"integer"}},"required":["query"]}"""),
            Schema("""{"type":"object","properties":{"hits":{"type":"array"}}}"""),
            ToolTier.Read, (input, _) => Task.FromResult<JsonNode?>(Search(input))));

        registry.Add(new ToolDefinition(
            "kb_read", "Read a knowledge base entry by path, or load a skill by its name (its title). Long entries are truncated; pass heading to read one section.",
            Schema("""{"type":"object","properties":{"path":{"type":"string","description":"Entry path, or a skill's name."},"name":{"type":"string","description":"A skill's name (its title)."},"heading":{"type":"string"}}}"""),
            Schema("""{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"},"truncated":{"type":"boolean"},"error":{"type":"string"}}}"""),
            ToolTier.Read, (input, _) => Task.FromResult<JsonNode?>(Read(input))));

        registry.Add(new ToolDefinition(
            "kb_list", "List the knowledge base entries (path, title, kind, tags).",
            Schema("""{"type":"object","properties":{}}"""),
            Schema("""{"type":"object","properties":{"entries":{"type":"array"}}}"""),
            ToolTier.Read, (_, _) => Task.FromResult<JsonNode?>(List())));

        registry.Add(new ToolDefinition(
            "kb_propose", "Propose a knowledge base change for a person to review. Never edits files. targetPath \"project-skill\" proposes the project skill (NewEntry: its whole text; ChangeEntry: a unified diff).",
            Schema("""{"type":"object","properties":{"kind":{"type":"string","enum":["NewEntry","ChangeEntry","MarkStale"]},"targetPath":{"type":"string"},"content":{"type":"string"},"reason":{"type":"string"}},"required":["kind","targetPath"]}"""),
            Schema("""{"type":"object","properties":{"id":{"type":"integer"},"status":{"type":"string"},"error":{"type":"string"}}}"""),
            ToolTier.Write, (input, _) => Task.FromResult<JsonNode?>(Propose(input))));
    }

    private static JsonNode Schema(string json) => JsonNode.Parse(json)!;

    private static JsonObject Error(string message) => new() { ["error"] = message };

    private JsonNode Search(JsonNode? input)
    {
        var query = Str(input, "query");
        if (string.IsNullOrWhiteSpace(query)) return Error("kb_search needs a query.");
        var limit = input?["limit"] is JsonValue l && l.TryGetValue<int>(out var n) ? Math.Clamp(n, 1, MaxSearchLimit) : 10;
        KbIndex.Build(projectRoot, indexDbPath, kbPath, workspaceRoot: workspaceRoot,
            extraEntries: ExtraEntries(KnowledgeScanner.ScanWithWorkspace(projectRoot, workspaceRoot, kbPath).Entries));
        var hits = KbIndex.Search(indexDbPath, query, Str(input, "kind"), Str(input, "tag"), limit);
        var array = new JsonArray();
        foreach (var h in hits)
        {
            array.Add(new JsonObject
            {
                ["path"] = h.Path,
                ["kind"] = h.Kind,
                ["tags"] = new JsonArray(h.Tags.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
                ["heading"] = h.Heading,
                ["tokens"] = h.Tokens,
                ["snippet"] = h.Snippet,
            });
        }

        return new JsonObject { ["hits"] = array };
    }

    private JsonNode List()
    {
        var array = new JsonArray();
        var projectEntries = KnowledgeScanner.ScanWithWorkspace(projectRoot, workspaceRoot, kbPath).Entries;
        foreach (var e in projectEntries.Concat(ExtraEntries(projectEntries)))
        {
            array.Add(new JsonObject
            {
                ["path"] = e.Path,
                ["title"] = e.Title,
                ["kind"] = e.Kind,
                ["tags"] = new JsonArray(e.Tags.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
            });
        }

        return new JsonObject { ["entries"] = array };
    }

    private JsonNode Read(JsonNode? input)
    {
        var name = Str(input, "name");
        var path = Str(input, "path");
        if (string.IsNullOrWhiteSpace(path)) path = name;
        if (string.IsNullOrWhiteSpace(path)) return Error("kb_read needs a path or a skill name.");
        var root = Path.GetFullPath(projectRoot);

        // A path is looked up exactly as before; only when that finds nothing is the value tried as a skill name.
        var byPath = ReadPath(root, path, Str(input, "heading"), out var found);
        if (found) return byPath;

        // A skill's name (its title) loads the whole skill file.
        if (FindSkill(root, path.Trim()) is { } skill)
        {
            var file = KnowledgeScanner.Resolve(HostOf(root, skill.Path), skill.Path);
            if (file is null || !File.Exists(file) || KnowledgeScanner.IsLink(file))
                return Error($"The skill '{skill.Title}' has no readable file at '{skill.Path}'.");
            string skillText;
            try { skillText = File.ReadAllText(file); }
            catch (IOException ex) { return Error($"Cannot read '{skill.Path}': {ex.Message}"); }
            return Content(skill.Path, skillText, Str(input, "heading"));
        }

        if (!LooksLikePath(path))
            return Error($"No skill named '{path}' and no knowledge base file at that path. Use kb_list to find names and paths.");

        return byPath;
    }

    /// <summary>The entry at a knowledge base path; <paramref name="found"/> is false when there is no entry there.</summary>
    private JsonNode ReadPath(string root, string path, string? heading, out bool found)
    {
        found = false;
        var relative = KnowledgeScanner.Normalize(path);
        if (relative.StartsWith(HomeKnowledge.PathPrefix, StringComparison.Ordinal)) return ReadHome(root, path, relative, heading, out found);
        if (relative.StartsWith(FolderKnowledge.PathPrefix, StringComparison.Ordinal)) return ReadFolder(root, path, relative, heading, out found);
        var kbRel = KnowledgeScanner.Normalize(string.IsNullOrWhiteSpace(kbPath) ? KnowledgeScanner.DefaultKbPath : kbPath);
        var resolved = KnowledgeScanner.Resolve(root, relative);
        if (resolved is null || !new[] { kbRel, KnowledgeScanner.AdrPath }.Any(folder =>
                KnowledgeScanner.Resolve(root, folder) is { } f
                && resolved.StartsWith(f.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            return Error($"Path '{path}' escapes the knowledge base root.");
        var full = resolved;

        var tree = KnowledgeScanner.ScanWithWorkspace(root, workspaceRoot, kbPath);
        var entry = tree.Find(Path.GetRelativePath(root, full).Replace('\\', '/'));
        if (entry is not null)
        {
            full = KnowledgeScanner.Resolve(HostOf(root, entry.Path), entry.Path) ?? full;
        }

        if (entry is null || !File.Exists(full))
            return Error($"No knowledge base file at '{path}'. Use kb_list or kb_search to find paths.");

        found = true;
        string text;
        try { text = File.ReadAllText(full); }
        catch (IOException ex) { return Error($"Cannot read '{path}': {ex.Message}"); }

        return Content(entry.Path, text, heading);
    }

    // A home entry (ADR 0129) is read from the entries the loader gives, never by a path under the project, so the path cannot leave the home folder.
    // When a project entry has the same relative path, that one is returned: the project wins.
    private JsonNode ReadHome(string root, string path, string relative, string? heading, out bool found)
    {
        found = false;
        var key = HomeKnowledge.OverrideKey(relative);
        var project = KnowledgeScanner.ScanWithWorkspace(root, workspaceRoot, kbPath).Entries;
        var home = homeEnabled ? HomeKnowledge.Load(true, homeFolder).Entries.FirstOrDefault(e => e.Path == relative) : null;
        if (home is null) return Error($"No knowledge base file at '{path}'. Use kb_list or kb_search to find paths.");

        var winner = project.FirstOrDefault(e => HomeKnowledge.OverrideKey(e.Path) == key);
        if (winner is not null) return ReadPath(root, winner.Path, heading, out found);

        // The person's knowledge folder wins over the home folder at the same key.
        if (FolderKnowledge.IsSet(knowledgeFolder)
            && FolderKnowledge.Load(knowledgeFolder).Entries.FirstOrDefault(e => HomeKnowledge.OverrideKey(e.Path) == key) is { } overriding)
        {
            found = true;
            return Content(overriding.Path, overriding.Body, heading);
        }

        found = true;
        return Content(home.Path, home.Body, heading);
    }

    // An entry of the person's knowledge folder (ADR 0273) is read from the entries the loader gives, so only a non-empty .md file inside
    // the folder is found: an empty file answers as not found. A project entry at the same key wins.
    private JsonNode ReadFolder(string root, string path, string relative, string? heading, out bool found)
    {
        found = false;
        var key = HomeKnowledge.OverrideKey(relative);
        var folder = FolderKnowledge.IsSet(knowledgeFolder) ? FolderKnowledge.Load(knowledgeFolder).Entries.FirstOrDefault(e => e.Path == relative) : null;
        if (folder is null) return Error($"No knowledge base file at '{path}'. Use kb_list or kb_search to find paths.");

        var winner = KnowledgeScanner.ScanWithWorkspace(root, workspaceRoot, kbPath).Entries.FirstOrDefault(e => HomeKnowledge.OverrideKey(e.Path) == key);
        if (winner is not null) return ReadPath(root, winner.Path, heading, out found);

        found = true;
        return Content(folder.Path, folder.Body, heading);
    }

    private JsonNode Content(string entryPath, string text, string? heading)
    {
        if (!string.IsNullOrWhiteSpace(heading))
        {
            var section = Section(text, heading);
            if (section is null) return Error($"No heading '{heading}' in '{entryPath}'.");
            text = section;
        }

        var truncated = text.Length > maxReadChars;
        if (truncated) text = text[..maxReadChars];
        return new JsonObject { ["path"] = entryPath, ["content"] = text, ["truncated"] = truncated };
    }

    /// <summary>
    /// The skill with this name (title, case-insensitive): a knowledge base entry of kind skill, else a repository
    /// asset skill when the project opted in to skills. Null when none has the name.
    /// </summary>
    private KbEntry? FindSkill(string root, string name)
    {
        bool Named(KbEntry e) => KbContextAssembler.IsSkill(e) && string.Equals(e.Title.Trim(), name, StringComparison.OrdinalIgnoreCase);
        return KnowledgeScanner.ScanWithWorkspace(root, workspaceRoot, kbPath).Entries.FirstOrDefault(Named)
            ?? RepoAssetKnowledge.Build(root, repoAssets, repoAssetFiles).FirstOrDefault(Named);
    }

    private static bool LooksLikePath(string value) =>
        value.Contains('/', StringComparison.Ordinal) || value.Contains('\\', StringComparison.Ordinal)
        || value.EndsWith(".md", StringComparison.OrdinalIgnoreCase);

    /// <summary>The section under a heading (case-insensitive), up to the next heading of the same or a higher level.</summary>
    internal static string? Section(string text, string heading)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var wanted = heading.Trim().TrimStart('#').Trim();
        var result = new StringBuilder();
        var level = 0;
        var fenced = false;
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal) || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal))
                fenced = !fenced;
            var n = 0;
            while (!fenced && n < line.Length && line[n] == '#') n++;
            var isHeading = !fenced && n is >= 1 and <= 6 && n < line.Length && line[n] == ' ';
            if (level == 0)
            {
                if (isHeading && string.Equals(line[n..].Trim().TrimEnd('#').Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                {
                    level = n;
                    result.AppendLine(line);
                }

                continue;
            }

            if (isHeading && n <= level) break;
            result.AppendLine(line);
        }

        return level == 0 ? null : result.ToString().TrimEnd();
    }

    private JsonNode Propose(JsonNode? input)
    {
        if (!Enum.TryParse<KbProposalKind>(Str(input, "kind"), ignoreCase: true, out var kind) || !Enum.IsDefined(kind))
            return Error("kind must be NewEntry, ChangeEntry or MarkStale.");
        KbProposal proposal;
        try
        {
            proposal = new KbProposal(kind, Str(input, "targetPath") ?? "", Str(input, "content") ?? "", [sourceTaskId], Str(input, "reason") ?? "");
        }
        catch (ArgumentException ex)
        {
            return Error(ex.Message);
        }

        var stored = proposals.Add(proposal);
        if (stored is null) return Error("This proposal was already proposed or rejected.");
        return new JsonObject { ["id"] = stored.Id, ["status"] = "pending" };
    }

    private static string? Str(JsonNode? input, string name) =>
        input?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
