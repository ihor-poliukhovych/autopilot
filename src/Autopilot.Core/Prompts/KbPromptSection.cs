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
    public const string SkillsHeading = "## Skills";
    public const string ChecklistHeading = "## Review checklist";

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
        var leftOut = entries.Where(e => !KbContextAssembler.IsSkill(e) && KbContextAssembler.IsChosenFor(e, roleName) && !chosen.Paths.Contains(e.Path)).ToList();
        var skills = KbContextAssembler.Skills(entries, roleName);
        var text = new StringBuilder();

        if (chosen.Items.Count > 0 || leftOut.Count > 0)
        {
            text.AppendLine(Heading);
            text.AppendLine();
            text.AppendLine("These knowledge base entries are chosen for your role. Follow them; where they conflict with the work item, say so. You cannot change these files.");
            text.AppendLine();
            foreach (var item in chosen.Items)
            {
                text.AppendLine($"<entry path=\"{item.Entry.Path}\" kind=\"{item.Entry.Kind}\" title=\"{item.Entry.Title}\">");
                text.AppendLine(item.Entry.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
                text.AppendLine("</entry>");
                text.AppendLine();
            }

            if (leftOut.Count > 0)
            {
                text.AppendLine("(Some entries were left out at the size limit. Read them with kb_read.)");
                foreach (var entry in leftOut)
                {
                    text.AppendLine($"- {entry.Path}");
                }

                text.AppendLine();
            }
        }

        text.Append(RenderSkills(skills));
        if (role == AgentRole.Reviewer)
        {
            text.Append(RenderChecklist(chosen.Items.Select(i => i.Entry)));
        }

        return text.ToString();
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
    /// tree) and the repository's own agent assets the project opted in to.
    /// </summary>
    public static async Task<IReadOnlyList<KbEntry>> LoadAsync(GitClient git, string commit, string projectRoot, string? repoAssets, CancellationToken ct)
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

        entries.AddRange(RepoAssetKnowledge.Build(projectRoot, repoAssets ?? RepoAssets.None));
        return entries;
    }
}
