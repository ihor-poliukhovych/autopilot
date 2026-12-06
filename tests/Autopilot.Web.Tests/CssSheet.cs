using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// app.css as parsed rules, so a test asks "what is the value of this property for this selector" instead of looking for
/// a piece of the file's text. A rule has one selector per entry of its selector list, the at-rule it sits in
/// (<c>null</c> at the top level, <c>(max-width: 900px)</c> inside <c>@media (max-width: 900px)</c>, the full
/// prelude for any other at-rule) and its declarations in source order. Comments, spacing and the order of the
/// selectors inside a list do not matter. The last declaration of a property wins, as in the cascade for equal specificity.
/// </summary>
internal sealed class CssSheet
{
    public sealed record Rule(string? Media, IReadOnlyList<string> Selectors, IReadOnlyList<(string Property, string Value)> Declarations)
    {
        public string? Get(string property) => Declarations.LastOrDefault(d => d.Property == property).Value;
    }

    private static readonly Lazy<CssSheet> App = new(() => Parse(WwwrootFiles.Read("app.css")));

    private CssSheet(List<Rule> rules) => Rules = rules;

    /// <summary>Every rule of the sheet in source order, rules inside at-rules included.</summary>
    public IReadOnlyList<Rule> Rules { get; }

    /// <summary>The parsed app.css.</summary>
    public static CssSheet Load() => App.Value;

    /// <summary>The rules whose selector list holds this selector, at this at-rule level (null: top level).</summary>
    public IEnumerable<Rule> For(string selector, string? media = null)
    {
        var want = Normalize(selector);
        var level = media is null ? null : Normalize(media);
        return Rules.Where(r => r.Media == level && r.Selectors.Contains(want));
    }

    /// <summary>True when some rule at this level has this selector.</summary>
    public bool Has(string selector, string? media = null) => For(selector, media).Any();

    /// <summary>The value of a property for a selector at an at-rule level, from the last rule that sets it, or null.</summary>
    public string? Value(string selector, string property, string? media = null) =>
        For(selector, media).Select(r => r.Get(property)).LastOrDefault(v => v is not null);

    /// <summary>Every rule whose some selector satisfies the test, at any level.</summary>
    public IEnumerable<Rule> Where(Func<string, bool> selector) => Rules.Where(r => r.Selectors.Any(selector));

    /// <summary>
    /// The declarations of rules with a selector matching the pattern whose value holds a raw colour (#abc, #aabbcc, and rgb( / rgba(
    /// when asked), as "selector { property: value }". The look keeps colours in tokens, so a test expects none.
    /// </summary>
    public IReadOnlyList<string> RawColours(string selectorPattern, bool includeRgb = false)
    {
        var colour = new Regex(includeRgb ? @"#[0-9a-fA-F]{3,8}\b|rgba?\(" : @"#[0-9a-fA-F]{3,8}\b");
        return Rules.SelectMany(r => r.Declarations
                .Where(d => colour.IsMatch(d.Value))
                .SelectMany(d => r.Selectors.Where(s => Regex.IsMatch(s, selectorPattern)).Select(s => $"{s} {{ {d.Property}: {d.Value} }}")))
            .ToList();
    }

    public static string Normalize(string text) => Regex.Replace(text.Trim(), @"\s+", " ");

    public static CssSheet Parse(string css)
    {
        var rules = new List<Rule>();
        ParseBlock(Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline), null, rules);
        return new CssSheet(rules);
    }

    private static void ParseBlock(string text, string? media, List<Rule> rules)
    {
        var i = 0;
        while (i < text.Length)
        {
            var start = i;
            while (i < text.Length && text[i] != '{' && text[i] != ';') i++;
            if (i >= text.Length) return;
            if (text[i] == ';') { i++; continue; }
            var prelude = Normalize(text[start..i]);
            var open = i;
            var depth = 0;
            char quote = '\0';
            for (; i < text.Length; i++)
            {
                var c = text[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c is '"' or '\'') quote = c;
                else if (c == '{') depth++;
                else if (c == '}' && --depth == 0) break;
            }

            var body = text[(open + 1)..Math.Min(i, text.Length)];
            i++;
            if (prelude.StartsWith('@'))
            {
                if (!body.Contains('{')) continue; // @font-face and the like: no rules to look up
                var level = prelude.StartsWith("@media ", StringComparison.Ordinal) ? prelude["@media ".Length..] : prelude;
                ParseBlock(body, level, rules);
            }
            else
            {
                rules.Add(new Rule(media, SplitTop(prelude, ',').Select(Normalize).Where(s => s.Length > 0).ToList(), Declarations(body)));
            }
        }
    }

    private static List<(string Property, string Value)> Declarations(string body) =>
        SplitTop(body, ';')
            .Select(d => (d, at: d.IndexOf(':')))
            .Where(x => x.at > 0)
            .Select(x => (x.d[..x.at].Trim().ToLowerInvariant(), Normalize(x.d[(x.at + 1)..])))
            .ToList();

    /// <summary>Splits at a separator that is outside parentheses and quotes (a url(data:...;base64) or :not(a, b) stays whole).</summary>
    private static List<string> SplitTop(string text, char separator)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        char quote = '\0';
        foreach (var c in text)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '\'') quote = c;
            else if (c is '(' or '[') depth++;
            else if (c is ')' or ']') depth--;
            else if (c == separator && depth == 0) { parts.Add(current.ToString()); current.Clear(); continue; }
            current.Append(c);
        }

        parts.Add(current.ToString());
        return parts;
    }
}
