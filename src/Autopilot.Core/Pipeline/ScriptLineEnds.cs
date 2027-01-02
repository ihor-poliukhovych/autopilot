using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// Where the expression body of an arrow function ends in a JavaScript or TypeScript file that writes no semicolons. Only an end
/// that is certain counts: a body that is cut too early loses its assertion, and changed calls of that helper then pass unseen.
/// So the line has to end with a whole value and the next one has to start with a word that cannot continue it. C# and Java are
/// never read this way: there an expression ends with its semicolon only.
/// </summary>
internal sealed partial class ScriptLineEnds
{
    private readonly bool[] _ends;
    // The first line with a template literal that the reading of the lines may have closed at the wrong quote.
    private readonly int _unsure;
    private readonly bool _tags;

    /// <param name="lines">Each line as written, its code without comments and with empty strings, and whether a string or comment
    /// is open at its end.</param>
    public ScriptLineEnds(IReadOnlyList<(string Raw, string Code, bool Open)> lines, string path)
    {
        // TypeScript without JSX is the only script in which "<" never starts a tag, whose text looks like code.
        _tags = !path.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
        _ends = new bool[lines.Count];
        var next = string.Empty;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var code = lines[i].Code.Trim();
            _ends[i] = !lines[i].Open && code.Length > 0 && IsWhole(code) && (next.Length == 0 || Starts(next));
            next = code.Length > 0 ? code : next;
        }

        while (_unsure < lines.Count && !(lines[_unsure].Open && OpenHole().IsMatch(lines[_unsure].Raw)))
        {
            _unsure++;
        }
    }

    // A hole that goes on over the next line, or holds a string: that can be a template of its own, whose quote looks like the end.
    [GeneratedRegex(@"\$\{(?![^{}'""`]*\})", RegexOptions.CultureInvariant)]
    private static partial Regex OpenHole();

    // The words after which an expression or a type goes on.
    [GeneratedRegex(@"(?<![\w$])(?:void|typeof|delete|await|yield|new|in|of|instanceof|as|satisfies|extends|implements|is|asserts|keyof|infer|readonly|unique|abstract|async|function|class|return|throw|case|else|do)$", RegexOptions.CultureInvariant)]
    private static partial Regex OpenWord();

    [GeneratedRegex(@"^(?!(?:instanceof|in|of|as|satisfies|extends|implements|is|class)(?![\w$]))[\p{L}_$]", RegexOptions.CultureInvariant)]
    private static partial Regex NewStatement();

    private static bool IsWhole(string code) =>
        (char.IsLetterOrDigit(code[^1]) || code[^1] is '_' or '$' or ')' or ']' or '}' or '"' or '\'' or '`') && !OpenWord().IsMatch(code);

    private static bool Starts(string code) => NewStatement().IsMatch(code);

    /// <summary>The body of an arrow function ends with the line, when no bracket is open there.</summary>
    /// <param name="angle">The body has a "&lt;" outside brackets.</param>
    public bool EndsBody(int line, bool angle) => _ends[line] && line < _unsure && !(angle && _tags);
}
