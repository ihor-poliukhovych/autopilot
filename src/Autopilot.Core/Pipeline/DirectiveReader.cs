using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>Reads the regions of the C# preprocessor conditions of a file.</summary>
internal static partial class DirectiveReader
{
    [GeneratedRegex(@"^#\s*(?<word>if|elif|else|endif)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Directive();

    /// <summary>Adds the regions and blanks the lines in the mask for the rest of the reading: "#if (X)" is no "if (X)".</summary>
    public static void Take(string text, char[] mask, List<FlowRegion> regions)
    {
        var open = new Stack<(int From, FlowItem First, FlowItem Item, int Group)>();
        void Close(int to)
        {
            var (from, _, item, group) = open.Pop();
            regions.Add(new FlowRegion(from, to, group, item));
        }

        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end;
            var at = start;
            while (at < end && char.IsWhiteSpace(mask[at]))
            {
                at++;
            }

            if (at < end && mask[at] == '#')
            {
                var (key, shown) = AssertionStatements.Compact(text, mask, at, end);
                var word = Directive().Match(shown).Groups["word"].Value;
                if (word == "if")
                {
                    open.Push((end, new FlowItem(key, shown), new FlowItem(key, shown), -1 - at));
                }
                else if (word.Length > 0 && open.Count > 0)
                {
                    var (_, first, _, group) = open.Peek();
                    Close(at);
                    if (word != "endif")
                    {
                        open.Push((end, first, new FlowItem($"{first.Key} {key}", $"{first.Shown} \u2026 {shown}"), group));
                    }
                }

                Array.Fill(mask, ' ', start, end - start);
            }

            start = end + 1;
        }

        while (open.Count > 0)
        {
            Close(text.Length + 1);
        }
    }
}
