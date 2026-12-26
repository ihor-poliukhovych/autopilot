using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Prompts;

/// <summary>
/// The knowledge base part of a role's prompt: the rule and context entries <see cref="KbContextAssembler"/> chooses
/// for the role (in full), the skills (one line each; loaded on demand with kb_read) and, for the reviewer, a
/// checklist with one item per chosen rule.
/// </summary>
public static class KbPromptSection
{
    public const string Heading = "## Knowledge base rules and context";
    public const string HomeHeading = "## Home folder knowledge";
    public const string FolderHeading = "## Knowledge folder";
    public const string SkillsHeading = "## Skills";
    public const string ChecklistHeading = "## Review checklist";
    public const string AdrHeading = "## Architecture decision records";
    public const string IndexHeading = "## Knowledge index";

    /// <summary>The front matter summary, else the first non-heading body line.</summary>
    internal static string IndexSummary(KbEntry entry) =>
        !string.IsNullOrWhiteSpace(entry.Summary) ? entry.Summary.Trim() : Description(entry);

    /// <summary>Token budget of the entries placed in full in one prompt: the same size as the context setting's limit.</summary>
    public const int TokenBudget = ProjectContext.MaxChars / 4;

    public static string RoleName(AgentRole role) => role.ToString().ToLowerInvariant();

    /// <summary>The entries placed in full for a role (never skills).</summary>
    public static KbContextResult Choose(IReadOnlyList<KbEntry> entries, AgentRole role) =>
        KbContextAssembler.Assemble(entries, dbPath: string.Empty, RoleName(role), taskText: string.Empty, TokenBudget);

    /// <summary>The prompt text for a role, or an empty string when the knowledge base gives the role nothing.</summary>
    public static string Render(IReadOnlyList<KbEntry> entries, AgentRole role)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return string.Empty;
        }

        var roleName = RoleName(role);
        var chosen = Choose(entries, role);
        var skills = KbContextAssembler.Skills(entries, roleName);
        var text = new StringBuilder();

        if (chosen.Items.Count > 0)
        {
            text.AppendLine(Heading);
            text.AppendLine();
            text.AppendLine("These knowledge base entries are chosen for your role. Follow them; where they conflict with the work item, say so. You cannot change these files.");
            text.AppendLine();
            foreach (var item in chosen.Items.Where(i => !HomeKnowledge.IsHome(i.Entry) && !FolderKnowledge.IsFolder(i.Entry)))
            {
                text.AppendLine($"<entry path=\"{item.Entry.Path}\" kind=\"{item.Entry.Kind}\" title=\"{item.Entry.Title}\">");
                text.AppendLine(item.Entry.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
                text.AppendLine("</entry>");
                text.AppendLine();
            }

            var folderItems = chosen.Items.Where(i => FolderKnowledge.IsFolder(i.Entry)).ToList();
            if (folderItems.Count > 0)
            {
                text.AppendLine($"{FolderHeading} (content hash {HomeKnowledge.Hash(entries.Where(FolderKnowledge.IsFolder))})");
                text.AppendLine();
                text.AppendLine("These entries come from a folder the user chose for this project. A project entry overrides one at the same path. You cannot change them.");
                text.AppendLine();
                foreach (var item in folderItems)
                {
                    text.AppendLine($"<entry path=\"{item.Entry.Path}\" kind=\"{item.Entry.Kind}\" title=\"{item.Entry.Title}\">");
                    text.AppendLine(item.Entry.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
                    text.AppendLine("</entry>");
                    text.AppendLine();
                }
            }

            var homeItems = chosen.Items.Where(i => HomeKnowledge.IsHome(i.Entry)).ToList();
            if (homeItems.Count > 0)
            {
                text.AppendLine($"{HomeHeading} (content hash {HomeKnowledge.Hash(entries.Where(HomeKnowledge.IsHome))})");
                text.AppendLine();
                text.AppendLine("These entries come from the user's home folder and apply to every project. A project entry overrides one at the same path. You cannot change them.");
                text.AppendLine();
                foreach (var item in homeItems)
                {
                    text.AppendLine($"<entry path=\"{item.Entry.Path}\" kind=\"{item.Entry.Kind}\" title=\"{item.Entry.Title}\">");
                    text.AppendLine(item.Entry.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
                    text.AppendLine("</entry>");
                    text.AppendLine();
                }
            }
        }

        var indexed = entries.Where(e => !chosen.Paths.Contains(e.Path) && !KbContextAssembler.IsSkill(e)
            && !string.Equals(e.Kind, KbKinds.Adr, StringComparison.OrdinalIgnoreCase) && KbContextAssembler.IsVisibleTo(e, roleName)).ToList();
        if (indexed.Count > 0)
        {
            text.AppendLine(IndexHeading);
            text.AppendLine();
            foreach (var entry in indexed)
            {
                text.AppendLine($"- {entry.Title}: {IndexSummary(entry)} ({entry.Path})");
            }

            text.AppendLine();
            text.AppendLine("Load an entry with kb_read, passing its path.");
            text.AppendLine();
        }

        text.Append(RenderAdrs(entries.Where(e => !chosen.Paths.Contains(e.Path)), role));
        text.Append(RenderSkills(skills));
        if (role == AgentRole.Reviewer)
        {
            text.Append(RenderChecklist(chosen.Items.Select(i => i.Entry)));
        }

        return text.ToString();
    }

    /// <summary>
    /// The architecture decision records (<c>docs/adr</c>) as an index for the triage, implementer and reviewer: one line
    /// per record with its status, loaded on demand with kb_read. Read-only context: the folder is not write-protected,
    /// so an agent can add a new record. Empty for the other roles or when there is no record.
    /// </summary>
    public static string RenderAdrs(IEnumerable<KbEntry> entries, AgentRole role)
    {
        if (role is not (AgentRole.Triage or AgentRole.Implementer or AgentRole.Reviewer))
        {
            return string.Empty;
        }

        var adrs = entries.Where(e => string.Equals(e.Kind, KbKinds.Adr, StringComparison.OrdinalIgnoreCase) && KbContextAssembler.IsVisibleTo(e, RoleName(role)))
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .ToList();
        if (adrs.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        text.AppendLine(AdrHeading);
        text.AppendLine();
        text.AppendLine("These records hold the project's accepted decisions. Do not contradict an accepted one without saying so. Load one with kb_read, passing its path; if you have no kb_read tool, read the file. A change to the architecture, a public setting contract, a security rule or an integration needs a new record in docs/adr in the same pull request (never edit an accepted record except its status). Take the number of a new record from `autopilot adr next` when that tool exists (never guess one); otherwise give it the next free number you see in docs/adr. Another task may take the same number first: the pool then renames your record to the next free number after a merge and fixes the number in the index and in your links, so look at the file name in docs/adr before you refer to your record again. Never renumber a record by hand and never keep a copy of it under another number.");
        text.AppendLine();
        foreach (var adr in adrs)
        {
            text.AppendLine($"- {adr.Title} [{AdrStatus(adr)}] ({adr.Path})");
        }

        text.AppendLine();
        return text.ToString();
    }

    /// <summary>The status of a record: the front matter value, else the first line under its "## Status" heading.</summary>
    internal static string AdrStatus(KbEntry adr)
    {
        if (!string.IsNullOrWhiteSpace(adr.Status))
        {
            return adr.Status;
        }

        var lines = adr.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).ToList();
        var at = lines.FindIndex(l => string.Equals(l, "## Status", StringComparison.OrdinalIgnoreCase));
        var status = at < 0 ? null : lines.Skip(at + 1).FirstOrDefault(l => l.Length > 0);
        return status ?? "no status";
    }

    /// <summary>One line per skill with its title and description, and how to load one. Empty when there are none.</summary>
    public static string RenderSkills(IReadOnlyList<KbEntry> skills)
    {
        if (skills.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        text.AppendLine(SkillsHeading);
        text.AppendLine();
        text.AppendLine("These skills are not loaded. When one applies to your work, load it with kb_read, passing its name (the title below) as the path, and follow it. If you have no kb_read tool, read the file shown in brackets instead.");
        text.AppendLine();
        foreach (var skill in skills)
        {
            text.AppendLine($"- {skill.Title}: {Description(skill)} ({skill.Path})");
        }

        text.AppendLine();
        return text.ToString();
    }

    /// <summary>One checklist item per rule entry. Empty when there is no rule.</summary>
    public static string RenderChecklist(IEnumerable<KbEntry> chosen)
    {
        var rules = chosen.Where(e => string.Equals(e.Kind, "rule", StringComparison.OrdinalIgnoreCase)).ToList();
        if (rules.Count == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        text.AppendLine(ChecklistHeading);
        text.AppendLine();
        text.AppendLine("Check the change against each project rule. Name every rule it breaks in your findings.");
        text.AppendLine();
        foreach (var rule in rules)
        {
            text.AppendLine($"- [ ] {rule.Title}");
        }

        text.AppendLine();
        return text.ToString();
    }

    /// <summary>
    /// A skill's one-line description. Repository asset skills carry only the description as their body; for
    /// knowledge base skills it is the first line of text after the title heading.
    /// </summary>
    internal static string Description(KbEntry skill)
    {
        var line = skill.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
        return line ?? "(no description)";
    }

    /// <summary>
    /// The knowledge base entries at a commit (the knowledge folder and docs/adr, read from git, never from the working
    /// tree), the entries of the workspace store when <paramref name="workspaceRoot"/> is given (ADR 0118), and the
    /// repository's own agent assets the project opted in to.
    /// </summary>
    public static async Task<IReadOnlyList<KbEntry>> LoadAsync(GitClient git, string commit, string projectRoot, string? repoAssets, CancellationToken ct, string? workspaceRoot = null, IReadOnlyList<string>? repoAssetFiles = null, bool home = true, string? homeFolder = null, Action<string>? warn = null, string? knowledgeFolder = null)
    {
        ArgumentNullException.ThrowIfNull(git);
        var entries = new List<KbEntry>();
        foreach (var (folder, kind) in new[] { (KnowledgeScanner.DefaultKbPath, (string?)null), (KnowledgeScanner.AdrPath, KbKinds.Adr) })
        {
            foreach (var file in await git.ListFilesAtAsync(commit, folder, ct).ConfigureAwait(false))
            {
                if (!file.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || entries.Any(e => e.Path == file))
                {
                    continue;
                }

                var text = await git.ReadFileAtAsync(commit, file, ct).ConfigureAwait(false);
                var entry = FrontMatter.Parse(file, text, kind);
                entries.Add(kind is null ? entry : entry with { Kind = kind });
            }
        }

        // The workspace store (ADR 0118): its entries are given next to the repository's, and one at the same path wins.
        if (!string.IsNullOrWhiteSpace(workspaceRoot) && Directory.Exists(workspaceRoot))
        {
            foreach (var entry in KnowledgeScanner.Scan(workspaceRoot).Entries.Where(e => !e.Path.StartsWith(KnowledgeScanner.AdrPath + "/", StringComparison.OrdinalIgnoreCase)))
            {
                entries.RemoveAll(e => e.Path == entry.Path);
                entries.Add(entry);
            }
        }

        entries.AddRange(RepoAssetKnowledge.Build(projectRoot, repoAssets ?? RepoAssets.None, repoAssetFiles));

        // The person's knowledge folder (ADR 0274) comes after the project's entries and before the home folder. A missing or
        // unreadable folder is a warning line; the run goes on without it. Empty files are not in its entries.
        if (FolderKnowledge.IsSet(knowledgeFolder))
        {
            var folderEntries = FolderKnowledge.Load(knowledgeFolder);
            if (folderEntries.Warning is not null)
            {
                warn?.Invoke(folderEntries.Warning);
            }

            entries.AddRange(FolderKnowledge.Overlay(entries, folderEntries.Entries));
        }

        // The workspace home folder (ADR 0129) comes last, so the budget counts the project's entries first and a project entry wins.
        var homeEntries = HomeKnowledge.Load(home, homeFolder);
        if (homeEntries.Warning is not null)
        {
            warn?.Invoke(homeEntries.Warning);
        }

        entries.AddRange(HomeKnowledge.Overlay(entries, homeEntries.Entries));
        return entries;
    }
}
