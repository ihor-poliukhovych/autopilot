using System.Text;
using Autopilot.Core.Config;

namespace Autopilot.Core.Git;

/// <summary>
/// Renders the branch name, commit message and pull request title from a project's templates. With no template
/// set, the results equal what <c>branchPrefix</c>, <c>commitStyle</c> and <see cref="CommitMessages"/> produce today.
/// Placeholders: {id}, {slug}, {subject}, {type}, {title}.
/// </summary>
public static class NamingTemplates
{
    public const string DefaultPrTitle = "[autopilot] {title}";
    public const int MaxSlugLength = 40;

    private const string ReviewSubject = "address review findings";

    public static readonly IReadOnlyList<string> Placeholders = ["id", "slug", "subject", "type", "title"];

    /// <summary>The branch template in effect: <c>branchTemplate</c>, else <c>branchPrefix</c> + "{id}".</summary>
    public static string EffectiveBranchTemplate(AutopilotConfig config) =>
        string.IsNullOrWhiteSpace(config.BranchTemplate) ? config.BranchPrefix + "{id}" : config.BranchTemplate;

    /// <summary>
    /// The text before <c>{id}</c> when <c>branchTemplate</c> can name task branches: it is set, its only placeholder is
    /// <c>{id}</c> (once), and something comes before it (so a branch never is just the id). Null otherwise.
    /// </summary>
    public static string? TemplatePrefix(string? template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return null;
        }

        var t = template.Trim();
        var at = t.IndexOf("{id}", StringComparison.Ordinal);
        if (at <= 0 || t.IndexOf("{id}", at + 4, StringComparison.Ordinal) >= 0)
        {
            return null;
        }

        var rest = t.Remove(at, 4);
        return rest.Contains('{', StringComparison.Ordinal) || rest.Contains('}', StringComparison.Ordinal) ? null : t[..at];
    }

    /// <summary>Why <c>branchTemplate</c> is not applied (it is set but not of the form "text{id}text"), or null.</summary>
    public static string? BranchTemplateNotAppliedReason(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return string.IsNullOrWhiteSpace(config.BranchTemplate) || TemplatePrefix(config.BranchTemplate) is not null
            ? null
            : $"branchTemplate \"{config.BranchTemplate}\" is not applied: only a template whose sole placeholder is {{id}}, with text before it (for example \"feat/{{id}}\"), names task branches; "
              + $"{{slug}}, {{title}}, {{type}} and {{subject}} change with the task, so a branch could not be found again by its id. Task branches use branchPrefix \"{config.BranchPrefix}\" + id.";
    }

    /// <summary>The prefix every task branch of the project starts with: the template's text before {id}, else <c>branchPrefix</c>.</summary>
    public static string TaskBranchPrefix(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return TemplatePrefix(config.BranchTemplate) ?? config.BranchPrefix;
    }

    /// <summary>The task branch of a task: <c>branchTemplate</c> when only {id} is in it, else <c>branchPrefix</c> + id. The one place that names it.</summary>
    public static string TaskBranch(AutopilotConfig config, string id)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(id);
        return TemplatePrefix(config.BranchTemplate) is not null
            ? config.BranchTemplate!.Trim().Replace("{id}", id, StringComparison.Ordinal)
            : config.BranchPrefix + id;
    }

    /// <summary>
    /// Names a task branch can have, the current one first: <see cref="TaskBranch"/>, then the old names a branch cut before
    /// the template was set may have (<c>branchPrefix</c> + id, "autopilot/" + id). Use it to find a branch by task id.
    /// </summary>
    public static IReadOnlyList<string> TaskBranchNames(AutopilotConfig config, string id) =>
        new[] { TaskBranch(config, id), config.BranchPrefix + id, LegacyPrefix + id }.Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The first of <see cref="TaskBranchNames"/> that exists, else the current name.</summary>
    public static async Task<string> ExistingTaskBranchAsync(AutopilotConfig config, string id, Func<string, CancellationToken, Task<bool>> exists, CancellationToken ct)
    {
        var names = TaskBranchNames(config, id);
        foreach (var name in names)
        {
            if (await exists(name, ct).ConfigureAwait(false))
            {
                return name;
            }
        }

        return names[0];
    }

    public const string LegacyPrefix = "autopilot/";

    /// <summary>The pull request title template in effect: <c>prTitleTemplate</c>, else "[autopilot] {title}".</summary>
    public static string EffectivePrTitleTemplate(AutopilotConfig config) =>
        string.IsNullOrWhiteSpace(config.PrTitleTemplate) ? DefaultPrTitle : config.PrTitleTemplate;

    public static string Branch(AutopilotConfig config, WorkItem item) =>
        Render(EffectiveBranchTemplate(config), item, null);

    /// <summary>The commit message of round 1 (the change) or a later round (review fixes).</summary>
    public static string Commit(AutopilotConfig config, WorkItem item, int round)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(config.CommitTemplate))
        {
            return CommitMessages.Build(config.CommitStyle, item, round);
        }

        return Render(config.CommitTemplate, item, round == 1 ? OneLine(item.Title) : ReviewSubject);
    }

    /// <summary>
    /// The message of a slice commit. Its first line comes from the slice title (<c>{subject}</c> in a
    /// <c>commitTemplate</c>), else from the task title when the slice has none, and is never longer than
    /// <see cref="CommitMessages.MaxFirstLine"/>.
    /// </summary>
    public static string SliceCommit(AutopilotConfig config, WorkItem item, string? sliceTitle)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(item);
        // Every run of white space, line breaks included, becomes one space.
        var title = string.Join(' ', (sliceTitle ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (title.Length == 0)
        {
            title = OneLine(item.Title);
        }

        if (string.IsNullOrWhiteSpace(config.CommitTemplate))
        {
            return CommitMessages.Slice(config.CommitStyle, item, title);
        }

        var room = CommitMessages.MaxFirstLine - Render(config.CommitTemplate, item, string.Empty).Split('\n')[0].Length;
        var lines = Render(config.CommitTemplate, item, room > 0 ? CommitMessages.CutAtWord(title, room) : title).Split('\n');
        lines[0] = CommitMessages.CutAtWord(lines[0].TrimEnd('\r'), CommitMessages.MaxFirstLine);
        return string.Join('\n', lines);
    }

    public static string PullRequestTitle(AutopilotConfig config, WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(item);
        return Render(EffectivePrTitleTemplate(config), item, null);
    }

    /// <summary>
    /// The pull request title the pipeline passes to the publisher: the rendered <c>prTitleTemplate</c> when one is set,
    /// else what <c>commitStyle</c> gives (null for the plain style, so the publisher uses its default title).
    /// </summary>
    public static string? PullRequestTitleOverride(AutopilotConfig config, WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(item);
        return string.IsNullOrWhiteSpace(config.PrTitleTemplate)
            ? CommitMessages.PullRequestTitle(config.CommitStyle, item)
            : Render(config.PrTitleTemplate, item, null);
    }

    /// <summary>Replaces the placeholders. {subject} falls back to the title when none is given.</summary>
    public static string Render(string template, WorkItem item, string? subject)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(item);
        var title = OneLine(item.Title);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["id"] = item.Id,
            ["slug"] = Slug(item.Title),
            ["subject"] = subject ?? title,
            ["type"] = CommitMessages.TypeFor(item.Labels),
            ["title"] = title.Length == 0 ? "change" : title,
        };

        var sb = new StringBuilder();
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] == '{')
            {
                var end = template.IndexOf('}', i);
                if (end > 0 && values.TryGetValue(template[(i + 1)..end], out var value))
                {
                    sb.Append(template[(i + 1)..end] is "title" or "subject" ? WithoutRepeatedTag(sb, value) : value);
                    i = end;
                    continue;
                }
            }

            sb.Append(template[i]);
        }

        return sb.ToString();
    }

    private static readonly System.Text.RegularExpressions.Regex TrailingTag =
        new(@"\[([^\[\]]+)\]\s*$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A template such as "{type}: [FE] {title}" puts a tag before the title; when the title already starts with the
    /// same tag, the tag is dropped from the title so it is not written twice.
    /// </summary>
    private static string WithoutRepeatedTag(StringBuilder written, string value)
    {
        var tail = TrailingTag.Match(written.ToString());
        if (!tail.Success)
        {
            return value;
        }

        var tag = "[" + tail.Groups[1].Value + "]";
        var trimmed = value.TrimStart();
        return trimmed.StartsWith(tag, StringComparison.OrdinalIgnoreCase)
            ? trimmed[tag.Length..].TrimStart()
            : value;
    }

    /// <summary>Lower case letters and digits joined by single dashes, cut at <see cref="MaxSlugLength"/>.</summary>
    public static string Slug(string? title)
    {
        var sb = new StringBuilder();
        foreach (var c in (title ?? string.Empty).ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(c);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        var slug = sb.ToString().Trim('-');
        if (slug.Length > MaxSlugLength)
        {
            slug = slug[..MaxSlugLength].Trim('-');
        }

        return slug.Length == 0 ? "change" : slug;
    }

    /// <summary>Problems with one template, each naming <paramref name="setting"/>. Empty when valid.</summary>
    public static IReadOnlyList<string> Validate(string setting, string? template, bool requireId)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(template))
        {
            return problems;
        }

        var depth = 0;
        var balanced = true;
        var name = new StringBuilder();
        var unknown = new List<string>();
        foreach (var c in template)
        {
            if (c == '{')
            {
                if (depth > 0) { balanced = false; }
                depth = 1;
                name.Clear();
            }
            else if (c == '}')
            {
                if (depth == 0)
                {
                    balanced = false;
                }
                else
                {
                    var n = name.ToString();
                    if (!Placeholders.Contains(n, StringComparer.Ordinal)) { unknown.Add(n); }
                    depth = 0;
                }
            }
            else if (depth > 0)
            {
                name.Append(c);
            }
        }

        if (depth > 0) { balanced = false; }

        var list = string.Join(", ", Placeholders.Select(p => "{" + p + "}"));
        if (!balanced)
        {
            problems.Add($"{setting} \"{template}\" has an unbalanced brace. Write each placeholder as {{name}}; known: {list}.");
        }

        foreach (var n in unknown.Distinct(StringComparer.Ordinal))
        {
            problems.Add($"{setting} \"{template}\" uses unknown placeholder {{{n}}}. Known: {list}.");
        }

        if (requireId && !template.Contains("{id}", StringComparison.Ordinal))
        {
            problems.Add($"{setting} \"{template}\" has no {{id}}. Without it two tasks would get the same branch name.");
        }

        return problems;
    }

    internal static string OneLine(string? text) =>
        string.Join(' ', (text ?? string.Empty).Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
}
