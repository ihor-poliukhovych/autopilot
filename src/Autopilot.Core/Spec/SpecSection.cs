using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Spec;

/// <summary>One question the Spec step answered for the owner.</summary>
public sealed record SpecDecision(string Question, string Answer);

/// <summary>What the Spec step writes into a task: requirements, UX and UI requirements, the mockup file and its own decisions.</summary>
public sealed record SpecContent(
    IReadOnlyList<string> Requirements,
    IReadOnlyList<string> UxAndUi,
    string? Mockup,
    IReadOnlyList<SpecDecision> Decisions);

/// <summary>
/// The "## Spec" section of a task description: the text from that heading to the next heading of level 1 or 2 (or the end).
/// Its own parts are level 3 headings. Triage ignores the section when it hashes the text, so writing it does not make the stored triage stale.
/// </summary>
public static partial class SpecSection
{
    public const string Heading = "## Spec";
    public const string NoMockupLabel = "mockup:none-needed";

    /// <summary>The label a person sets when a UI task needs no mockup. It counts only as a label, never as text.</summary>
    public static bool HasNoMockupLabel(IEnumerable<string>? labels) =>
        labels?.Any(l => string.Equals(l.Trim(), NoMockupLabel, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The path of the mockup file of task <paramref name="id"/>, relative to the repository root.</summary>
    public static string MockupPath(string id) => $"docs/design/task-{id}-mockup.html";

    [GeneratedRegex(@"^\s{0,3}##\s+spec\s*#*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HeadingLine();

    [GeneratedRegex(@"^\s{0,3}#{1,2}\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex TopHeading();

    [GeneratedRegex(@"^\s{0,3}###\s+(.+?)\s*#*\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex PartHeading();

    [GeneratedRegex(@"(?<![\w/.-])docs/(?:[A-Za-z0-9_.-]+/)*[A-Za-z0-9_.-]+\.html\b", RegexOptions.CultureInvariant)]
    private static partial Regex MockupLink();

    private static (int Start, int End) Find(string[] lines)
    {
        var start = Array.FindIndex(lines, l => HeadingLine().IsMatch(l));
        if (start < 0)
        {
            return (-1, -1);
        }

        var end = start + 1;
        while (end < lines.Length && !TopHeading().IsMatch(lines[end]))
        {
            end++;
        }

        return (start, end);
    }

    private static string[] Lines(string? body) => (body ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    /// <summary>The body without the Spec section.</summary>
    public static string Strip(string? body)
    {
        var lines = Lines(body);
        var (start, end) = Find(lines);
        if (start < 0)
        {
            return body ?? string.Empty;
        }

        return string.Join('\n', lines.Take(start).Concat(lines.Skip(end))).TrimEnd();
    }

    /// <summary>The text of the Spec section after its heading, or null when the body has none.</summary>
    public static string? Extract(string? body)
    {
        var lines = Lines(body);
        var (start, end) = Find(lines);
        return start < 0 ? null : string.Join('\n', lines.Skip(start + 1).Take(end - start - 1)).Trim();
    }

    /// <summary>The body with the Spec section written at its end; an earlier Spec section is replaced.</summary>
    public static string Write(string? body, SpecContent spec)
    {
        var rest = Strip(body).TrimEnd();
        return (rest.Length == 0 ? string.Empty : rest + "\n\n") + Render(spec);
    }

    public static string Render(SpecContent spec)
    {
        var text = new StringBuilder();
        text.AppendLine(Heading).AppendLine();
        AppendList(text, "Requirements", spec.Requirements);
        AppendList(text, "UX and UI", spec.UxAndUi);
        text.AppendLine("### Mockup").AppendLine();
        text.AppendLine(string.IsNullOrWhiteSpace(spec.Mockup) ? "None." : $"[{spec.Mockup}]({spec.Mockup})").AppendLine();
        text.AppendLine("### Decided by Autopilot").AppendLine();
        if (spec.Decisions.Count == 0)
        {
            text.AppendLine("Nothing was left open.");
        }

        foreach (var d in spec.Decisions)
        {
            text.AppendLine($"- Question: {OneLine(d.Question)} Answer: {OneLine(d.Answer)}");
        }

        return text.ToString().TrimEnd();
    }

    private static void AppendList(StringBuilder text, string name, IReadOnlyList<string> items)
    {
        text.AppendLine("### " + name).AppendLine();
        if (items.Count == 0)
        {
            text.AppendLine("None.");
        }

        foreach (var item in items)
        {
            text.AppendLine("- " + OneLine(item));
        }

        text.AppendLine();
    }

    private static string OneLine(string text) => Regex.Replace(text ?? string.Empty, @"\s+", " ").Trim();

    /// <summary>The parts of the section by name (Requirements, UX and UI, Mockup, Decided by Autopilot); empty when there is no section.</summary>
    public static IReadOnlyDictionary<string, string> Parts(string? body)
    {
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Extract(body) is not { } text)
        {
            return parts;
        }

        string? name = null;
        var current = new StringBuilder();
        void Flush()
        {
            if (name is not null)
            {
                parts[name] = current.ToString().Trim();
            }

            current.Clear();
        }

        foreach (var line in text.Split('\n'))
        {
            if (PartHeading().Match(line) is { Success: true } m)
            {
                Flush();
                name = m.Groups[1].Value.Trim();
            }
            else
            {
                current.AppendLine(line);
            }
        }

        Flush();
        return parts;
    }

    [GeneratedRegex(@"^\s{0,3}##\s+mockup\s*#*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MockupHeadingLine();

    [GeneratedRegex(@"\]\(attachment:[0-9a-f]{32}\.(?:png|jpg|gif|webp)\)", RegexOptions.CultureInvariant)]
    private static partial Regex ImageRef();

    /// <summary>
    /// True when the task counts as having a mockup: an image in the description, a link to an HTML file under <c>docs/</c> inside its
    /// "## Spec" or "## Mockup" section, or the label <c>mockup:none-needed</c>. A claim anywhere else in the text counts for nothing.
    /// </summary>
    public static bool HasMockup(string? body, IEnumerable<string>? labels, bool hasImages = false)
    {
        if (HasNoMockupLabel(labels) || hasImages || ImageRef().IsMatch(body ?? string.Empty))
        {
            return true;
        }

        var lines = Lines(body);
        var sections = new List<string>();
        if (Extract(body) is { } spec)
        {
            sections.Add(spec);
        }

        var start = Array.FindIndex(lines, l => MockupHeadingLine().IsMatch(l));
        if (start >= 0)
        {
            var end = start + 1;
            while (end < lines.Length && !TopHeading().IsMatch(lines[end]))
            {
                end++;
            }

            sections.Add(string.Join('\n', lines.Skip(start + 1).Take(end - start - 1)));
        }

        return sections.Any(s => MockupLink().Matches(s).Any(m => !m.Value.Split('/').Contains("..")));
    }
}
