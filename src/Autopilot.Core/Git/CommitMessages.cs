using System.Text;
using Autopilot.Core.Config;

namespace Autopilot.Core.Git;

/// <summary>
/// Words the commits the agent makes and the title of its draft pull request. The default is a
/// Conventional Commits subject (<c>type(scope): subject</c>) so a project's commit-msg hook accepts it,
/// with the work item id in a <c>Refs:</c> footer. The <c>id-conventional</c> style puts the id first
/// instead (<c>#784 fix(gate): subject</c>) and drops the footer; <c>plain</c> writes <c>&lt;id&gt;: &lt;title&gt;</c>.
/// The first line is never longer than <see cref="MaxFirstLine"/>. No tool trailer is ever added.
/// </summary>
public static class CommitMessages
{
    /// <summary>The longest first line the project's hook accepts.</summary>
    public const int MaxFirstLine = 72;

    private const string ScopeLabelPrefix = "scope:";
    private const string ReviewSubject = "address review findings";

    /// <summary>The whole commit message of round 1 (the change) or a later round (review fixes).</summary>
    public static string Build(string? style, WorkItem item, int round)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsPlain(style))
        {
            return round == 1 ? $"{item.Id}: {item.Title}" : $"{item.Id}: {ReviewSubject}";
        }

        var title = round == 1 ? item.Title : ReviewSubject;
        return Message(style, item.Id, TypeFor(item.Labels), ScopeFor(item.Labels), title, fit: true);
    }

    /// <summary>
    /// The message of a slice commit: like round 1 of <see cref="Build"/>, with the first line made from
    /// <paramref name="title"/> (one line, the slice's title). The plain style is cut to <see cref="MaxFirstLine"/> too.
    /// </summary>
    public static string Slice(string? style, WorkItem item, string title)
    {
        ArgumentNullException.ThrowIfNull(item);
        return IsPlain(style)
            ? CutAtWord($"{item.Id}: {title}", MaxFirstLine)
            : Message(style, item.Id, TypeFor(item.Labels), ScopeFor(item.Labels), title, fit: true);
    }

    /// <summary>
    /// The message of the commit that merges the base into a task branch. Always conventional, whatever the style,
    /// because a project's commit-msg hook rejects any other first line (a merge commit with a git-made subject is the
    /// hook's own exception, but not every hook has it).
    /// </summary>
    public static string MergeBase(string baseBranch, string branch) =>
        Housekeeping("chore", "pool", $"merge {baseBranch} into {branch}", null);

    /// <summary>The message of the commit that rebuilds a kept task branch with only the changes to the task's paths.</summary>
    public static string Rebuild(string baseBranch, string branch, string keptBranch) =>
        Housekeeping("chore", "pool", $"rebuild {branch} from {baseBranch}",
            $"The branch holds only the changes to the task's paths of {keptBranch}.");

    /// <summary>The message of the one commit of the throw-away repository an eval runs in.</summary>
    public const string EvalSnapshot = "chore(eval): snapshot the project";

    /// <summary>A conventional first line cut to <see cref="MaxFirstLine"/>, then the optional body.</summary>
    private static string Housekeeping(string type, string scope, string subject, string? body)
    {
        var first = $"{type}({scope}): ";
        var line = first + Fit(subject, MaxFirstLine - first.Length);
        return body is null ? line : line + "\n\n" + body;
    }

    /// <summary>A line no longer than <paramref name="max"/>, cut at a word when one is near enough.</summary>
    internal static string CutAtWord(string line, int max)
    {
        if (line.Length <= max)
        {
            return line;
        }

        var cut = line.LastIndexOf(' ', max);
        return (cut >= max / 2 ? line[..cut] : line[..max]).TrimEnd(' ', '.', ',', ';', ':', '-', '(', '[');
    }

    /// <summary>The message of the commit that keeps what an agent had not committed when its run stopped.</summary>
    public static string Unfinished(string? style, string workItemId) =>
        IsPlain(style) ? $"{workItemId}: save unfinished work" : Message(style, workItemId, "chore", null, "save unfinished work", fit: false);

    /// <summary>The message of the Spec step's mockup commit, the first commit of the branch.</summary>
    public static string Mockup(string? style, WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return IsPlain(style)
            ? $"{item.Id}: mockup for {item.Title}"
            : Message(style, item.Id, "docs", "design", $"add the mockup for task {item.Id}", fit: true);
    }

    /// <summary>The message of the red-test step's commit: the failing tests, before any production change.</summary>
    public static string FailingTests(string? style, WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return IsPlain(style)
            ? $"{item.Id}: failing tests for {item.Title}"
            : Message(style, item.Id, "test", null, $"failing tests for {item.Title}", fit: true);
    }

    /// <summary>The first line of the conventional commit, without the id: the pull request title of the <c>conventional</c> style.</summary>
    public static string Subject(WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return Header(TypeFor(item.Labels), ScopeFor(item.Labels), item.Title, string.Empty);
    }

    /// <summary>The pull request title, or null for the plain style (the publisher keeps its own wording).</summary>
    public static string? PullRequestTitle(string? style, WorkItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return IsPlain(style) ? null : Header(TypeFor(item.Labels), ScopeFor(item.Labels), item.Title, IdPrefix(style, item.Id));
    }

    /// <summary>
    /// The <c>#&lt;id&gt; </c> that starts a first line in the <c>id-conventional</c> style, else empty. An id that is not
    /// a task number or key (the knowledge base branch's <c>kb/updates</c>, say) gets no prefix.
    /// </summary>
    public static string IdPrefix(string? style, string? id) =>
        IsIdFirst(style) && IsTaskId(id) ? $"#{id} " : string.Empty;

    /// <summary>The commit type for the labels: fix, docs, test, refactor, perf, ci, build, chore, else feat.</summary>
    public static string TypeFor(IEnumerable<string>? labels)
    {
        var set = (labels ?? []).Select(l => l.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        if (set.Overlaps(["bug", "fix", "defect", "regression"])) { return "fix"; }
        if (set.Overlaps(["docs", "documentation"])) { return "docs"; }
        if (set.Overlaps(["test", "tests"])) { return "test"; }
        if (set.Contains("refactor")) { return "refactor"; }
        if (set.Overlaps(["perf", "performance"])) { return "perf"; }
        if (set.Contains("ci")) { return "ci"; }
        if (set.Contains("build")) { return "build"; }
        if (set.Overlaps(["chore", "maintenance"])) { return "chore"; }
        return "feat";
    }

    /// <summary>The scope from a <c>scope:xyz</c> label, cleaned to lower case letters, digits and dashes; null when there is none.</summary>
    public static string? ScopeFor(IEnumerable<string>? labels)
    {
        foreach (var label in labels ?? [])
        {
            var trimmed = label.Trim();
            if (!trimmed.StartsWith(ScopeLabelPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var scope = new StringBuilder();
            foreach (var c in trimmed[ScopeLabelPrefix.Length..].ToLowerInvariant())
            {
                if (IsAsciiAlnum(c))
                {
                    scope.Append(c);
                }
                else if (c is '-' or '_' or ' ' or '/' or '.')
                {
                    scope.Append('-');
                }
            }

            var clean = scope.ToString().Trim('-');
            if (clean.Length is > 0 and <= 30)
            {
                return clean;
            }
        }

        return null;
    }

    /// <summary>The first line, then the <c>Refs:</c> footer unless the id already starts the first line.</summary>
    private static string Message(string? style, string id, string type, string? scope, string title, bool fit)
    {
        var prefix = IdPrefix(style, id);
        var first = fit ? Header(type, scope, title, prefix) : prefix + type + (scope is null ? string.Empty : $"({scope})") + ": " + title;
        return prefix.Length > 0 ? first : first + "\n\nRefs: #" + id;
    }

    private static string Header(string type, string? scope, string title, string idPrefix)
    {
        var prefix = idPrefix + type + (scope is null ? string.Empty : $"({scope})") + ": ";
        return prefix + Fit(title, MaxFirstLine - prefix.Length);
    }

    /// <summary>One line, first letter lower case, no leading symbol or final full stop, cut at a word to fit <paramref name="max"/>.</summary>
    private static string Fit(string? title, int max)
    {
        var line = string.Join(' ', (title ?? string.Empty).Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        var start = 0;
        while (start < line.Length && !IsAsciiAlnum(char.ToLowerInvariant(line[start])))
        {
            start++;
        }

        line = start < line.Length ? char.ToLowerInvariant(line[start]) + line[(start + 1)..] : "update";
        line = CutAtWord(line, max).TrimEnd(' ', '.', ',', ';', ':', '-', '(', '[');
        return line.Length == 0 ? "update" : line;
    }

    private static bool IsAsciiAlnum(char c) => c is >= 'a' and <= 'z' or >= '0' and <= '9';

    private static bool IsPlain(string? style) => string.Equals(style, CommitStyles.Plain, StringComparison.Ordinal);

    private static bool IsIdFirst(string? style) => string.Equals(style, CommitStyles.IdConventional, StringComparison.Ordinal);

    private static bool IsTaskId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 30 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
