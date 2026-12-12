using System.Text;

namespace Autopilot.Core.Prompts;

/// <summary>The detailed description of a triage result as plain text (ADR 0156), for prompts, the triage markdown and tracker comments.</summary>
public static class TriageDetailText
{
    /// <summary>The section heading and the names of its four parts in one language.</summary>
    public sealed record Headings(string Title, string Asked, string Context, string Expected, string OpenPoints);

    public static Headings English { get; } = new("Detailed description (by Autopilot triage)", "What is asked:", "What the code shows:", "Expected behaviour:", "Open points:");

    /// <summary>The four parts, without the section title; an empty part is left out.</summary>
    public static string Render(TriageDetail detail, Headings headings)
    {
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentNullException.ThrowIfNull(headings);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(detail.Asked))
        {
            parts.Add(headings.Asked + "\n" + detail.Asked.Trim());
        }

        void List(string heading, IReadOnlyList<string> items)
        {
            if (items.Count > 0)
            {
                var part = new StringBuilder(heading);
                foreach (var item in items)
                {
                    part.Append("\n- ").Append(item);
                }

                parts.Add(part.ToString());
            }
        }

        List(headings.Context, detail.Context);
        List(headings.Expected, detail.Expected);
        List(headings.OpenPoints, detail.OpenPoints);
        return string.Join("\n\n", parts);
    }
}
