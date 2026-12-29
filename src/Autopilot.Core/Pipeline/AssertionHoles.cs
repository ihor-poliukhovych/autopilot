namespace Autopilot.Core.Pipeline;

/// <summary>
/// Whether a hole of a plain interpolated C# string that does not close on its line can be read to its end (ADR 0303). Only
/// simple code counts. A comment, a format clause, a character or string with an escape, a nested verbatim, raw or
/// interpolated string, or anything else that could be read in two ways makes the answer no, and the string then ends with
/// its line, as it does for a hole that nothing is known about.
/// </summary>
internal static partial class AssertionStatements
{
    private static bool HoleIsCertain(string[] lines, int line, int at)
    {
        var braces = 0;
        var round = 0;
        for (var n = line; n < lines.Length; n++)
        {
            var text = lines[n];
            for (var i = n == line ? at : 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '{')
                {
                    braces++;
                }
                else if (c == '}')
                {
                    if (--braces == 0)
                    {
                        return StringCloses(lines, n, i + 1);
                    }
                }
                else if (c is '(' or '[')
                {
                    round++;
                }
                else if (c is ')' or ']')
                {
                    round--;
                }
                else if (c is '/' or '#' or '\\' or '`' or '@' or '$' || (c == ':' && braces == 1 && round == 0))
                {
                    return false;
                }
                else if (c == '"')
                {
                    var end = text.IndexOf('"', i + 1);
                    if (end < 0 || (end + 1 < text.Length && text[end + 1] == '"') || text.AsSpan(i, end - i).Contains('\\'))
                    {
                        return false;
                    }

                    i = end;
                }
                else if (c == '\'')
                {
                    if (i + 2 >= text.Length || text[i + 1] == '\\' || text[i + 2] != '\'')
                    {
                        return false;
                    }

                    i += 2;
                }
            }
        }

        return false;
    }

    // The text after a hole: the string ends on this line, or another hole that can be read goes on.
    private static bool StringCloses(string[] lines, int line, int from)
    {
        var text = lines[line];
        for (var i = from; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                return true;
            }

            if (text[i] == '\\' || (text[i] == '{' && i + 1 < text.Length && text[i + 1] == '{'))
            {
                i++;
            }
            else if (text[i] == '{')
            {
                return HoleIsCertain(lines, line, i);
            }
        }

        return false;
    }
}
