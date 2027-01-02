using System.Text.RegularExpressions;

namespace Autopilot.Core.Facts;

/// <summary>
/// A <c>dotnet test</c> command taken apart at its own <c>--filter</c>, so that a run of some classes can keep what the project
/// leaves out. A filter that cannot be read for certain is not touched: the command then counts as one without a filter.
/// </summary>
/// <param name="Before">The command up to the filter; the whole trimmed command when <paramref name="Filter"/> is null.</param>
/// <param name="Filter">The value of the filter without its quotes, or null.</param>
/// <param name="After">What follows the filter.</param>
public sealed partial record DotnetTestFilter(string Before, string? Filter, string After)
{
    // The option stands outside quotes, and its value is one plain word or one double-quoted text in which no shell replaces anything.
    // A backslash before a quote, a single quote or a "$" would need the rules of the shell that runs the command.
    [GeneratedRegex("""^(?<before>(?:[^'"\\]|\\(?!['"])|"(?:[^"\\]|\\(?!"))*")*?)\s+--filter(?:\s+|[=:])(?:"(?<value>[^"\\$`%\r\n]+)"|(?<value>\w[\w.~=!+:,/@-]*))(?=\s|$)(?<after>.*)$""", RegexOptions.CultureInvariant)]
    private static partial Regex OneFilter();

    public static DotnetTestFilter Read(string testCommand)
    {
        ArgumentNullException.ThrowIfNull(testCommand);
        const string option = "--filter";
        var command = testCommand.Trim();
        var whole = new DotnetTestFilter(command, null, string.Empty);
        var at = command.IndexOf(option, StringComparison.Ordinal);
        // A second filter, or an option that only starts like one, leaves open what the command selects.
        if (at < 0 || command.IndexOf(option, at + 1, StringComparison.Ordinal) >= 0 || OneFilter().Match(command) is not { Success: true } match)
        {
            return whole;
        }

        var before = match.Groups["before"].Value;
        var value = match.Groups["value"].Value.Trim();
        // After a lone "--" stand the settings of the test platform, not options.
        return value.Length == 0 || !IsBalanced(value) || before.Split(' ').Contains("--")
            ? whole
            : new DotnetTestFilter(before, value, match.Groups["after"].Value);
    }

    /// <summary>The command that runs only the tests of the filter, and of those only the ones that the command's own filter selects.</summary>
    public string With(string filter) => Filter is null
        ? $"{Before} --filter \"{filter}\""
        : $"{Before} --filter \"({filter})&({Filter})\"{After}";

    // ")|(" would take the brackets around the value apart.
    private static bool IsBalanced(string value)
    {
        var depth = 0;
        foreach (var c in value)
        {
            depth += c == '(' ? 1 : c == ')' ? -1 : 0;
            if (depth < 0)
            {
                return false;
            }
        }

        return depth == 0;
    }
}
