using System.Text.RegularExpressions;

namespace Autopilot.Core.Tasks;

/// <summary>
/// The "## Acceptance tests" section of a task body: one bullet per acceptance test (AT), written by a person.
/// <see cref="Parse"/> splits a body into the user story (the text without the section) and the ordered list of AT;
/// <see cref="Render"/> writes the section back.
/// </summary>
public static class AcceptanceTestsSection
{
    public const string Heading = "## Acceptance tests";

    private static readonly Regex HeadingLine = new(@"^\s{0,3}##\s+acceptance\s+tests\s*#*\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnyHeading = new(@"^\s{0,3}#{1,6}\s+\S", RegexOptions.CultureInvariant);
    private static readonly Regex Bullet = new(@"^\s*(?:[-*+]|\d+[.)])\s+(.*)$", RegexOptions.CultureInvariant);

    /// <summary>The user story text without the section, and the AT in their written order.</summary>
    public static (string Story, IReadOnlyList<string> Items) Parse(string? body)
    {
        if (string.IsNullOrEmpty(body))
        {
            return (string.Empty, []);
        }

        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => HeadingLine.IsMatch(l));
        if (start < 0)
        {
            return (body, []);
        }

        var end = start + 1;
        var items = new List<string>();
        for (; end < lines.Length; end++)
        {
            var line = lines[end];
            if (AnyHeading.IsMatch(line) && !Bullet.IsMatch(line))
            {
                break;
            }

            var m = Bullet.Match(line);
            if (m.Success)
            {
                var text = m.Groups[1].Value.Trim();
                if (text.Length > 0)
                {
                    items.Add(text);
                }
            }
            else if (line.Trim().Length > 0 && items.Count > 0 && char.IsWhiteSpace(line[0]))
            {
                // A continuation line of the previous bullet.
                items[^1] = items[^1] + " " + line.Trim();
            }
        }

        var before = string.Join('\n', lines.Take(start)).TrimEnd();
        var after = string.Join('\n', lines.Skip(end)).Trim();
        var story = before.Length > 0 && after.Length > 0 ? before + "\n\n" + after : before + after;
        return (story.Trim(), items);
    }

    /// <summary>The section text for a list of AT, or an empty string when there are none.</summary>
    public static string Render(IReadOnlyList<string> items) =>
        items.Count == 0 ? string.Empty : Heading + "\n\n" + string.Join('\n', items.Select(i => "- " + i));

    /// <summary>A body made of the story and the AT section.</summary>
    public static string Compose(string story, IReadOnlyList<string> items)
    {
        var section = Render(items);
        return section.Length == 0 ? story : story.Length == 0 ? section : story.TrimEnd() + "\n\n" + section;
    }
}
