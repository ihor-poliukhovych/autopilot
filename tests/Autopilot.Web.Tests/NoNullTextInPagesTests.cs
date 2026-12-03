using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// The browser's own <c>append</c>, <c>prepend</c>, <c>replaceChildren</c>, <c>before</c> and <c>after</c> turn a null
/// argument into the text "null". On 1 Dec a colleague saw "nullnull" under the version in Settings and "null" under the
/// model table of a task. A part that may be missing goes through <c>put</c> (or <c>append</c>) of dom.js, which skips it.
/// </summary>
public sealed partial class NoNullTextInPagesTests
{
    private static DirectoryInfo Scripts()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "js");
            if (Directory.Exists(path)) return new DirectoryInfo(path);
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("wwwroot/js");
    }

    [Fact]
    public void No_native_dom_insert_gets_an_argument_that_can_be_null()
    {
        var found = new List<string>();
        foreach (var file in Scripts().GetFiles("*.js"))
        {
            var text = File.ReadAllText(file.FullName);
            foreach (Match call in NativeInsert().Matches(text))
            {
                foreach (var argument in Arguments(text, call.Index + call.Length))
                {
                    var a = argument.Trim();
                    if (MayBeNull().IsMatch(a))
                    {
                        var line = text[..call.Index].Count(c => c == '\n') + 1;
                        found.Add($"{file.Name}:{line} {a.ReplaceLineEndings(" ")[..Math.Min(80, a.Length)]}");
                    }
                }
            }
        }

        Assert.True(found.Count == 0, "Use put() of dom.js for parts that may be missing:\n" + string.Join('\n', found));
    }

    [Fact]
    public void The_check_finds_a_ternary_with_null_in_a_native_append() =>
        Assert.Contains(Arguments("el.append(a, x ? h('p') : null);", "el.append(".Length), a => MayBeNull().IsMatch(a.Trim()));

    // The top-level arguments of the call whose opening parenthesis ends just before start.
    private static List<string> Arguments(string s, int start)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        char? quote = null;
        for (var i = start; i < s.Length; i++)
        {
            var c = s[i];
            if (quote is not null)
            {
                current.Append(c);
                if (c == '\\' && i + 1 < s.Length) { current.Append(s[++i]); continue; }
                if (c == quote) quote = null;
                continue;
            }

            switch (c)
            {
                case '\'' or '"' or '`': quote = c; current.Append(c); break;
                case '(' or '[' or '{': depth++; current.Append(c); break;
                case ')' or ']' or '}' when depth == 0: result.Add(current.ToString()); return result;
                case ')' or ']' or '}': depth--; current.Append(c); break;
                case ',' when depth == 0: result.Add(current.ToString()); current.Clear(); break;
                default: current.Append(c); break;
            }
        }

        return result;
    }

    [GeneratedRegex(@"[\w)\]]\.(append|prepend|replaceChildren|before|after)\(")]
    private static partial Regex NativeInsert();

    [GeneratedRegex(@"(:\s*null|\?\?\s*null)$")]
    private static partial Regex MayBeNull();
}
