using System.Text.RegularExpressions;

namespace Autopilot.Core.Mcp;

/// <summary>
/// The <c>env</c> block of a project MCP server (ADR 0245). Autopilot expands <c>${VAR}</c> and <c>${VAR:-default}</c> from its own
/// environment when it writes the run's mcp.json. An unset <c>${VAR}</c> without a default expands to an empty string (the name stays
/// in the entry, so the server sees an empty variable, not the inherited one). A literal value is copied as written.
/// </summary>
public static partial class McpEnvironment
{
    [GeneratedRegex(@"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?::-(?<default>[^}]*))?\}")]
    private static partial Regex Reference();

    // Only the start of a reference, so that one inside the default of another is found too.
    [GeneratedRegex(@"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex ReferenceStart();

    /// <summary>The value with every reference replaced; a name that is unset or empty takes its default, else empty.</summary>
    public static string Expand(string value, Func<string, string?> getEnvironment) =>
        Reference().Replace(value, m =>
        {
            var set = getEnvironment(m.Groups["name"].Value);
            if (!string.IsNullOrEmpty(set))
            {
                return set;
            }

            return m.Groups["default"].Success ? m.Groups["default"].Value : string.Empty;
        });

    /// <summary>The names the value refers to that are not set (or empty) and have no default.</summary>
    public static IReadOnlyList<string> Unset(string value, Func<string, string?> getEnvironment) =>
        [.. Reference().Matches(value)
            .Where(m => !m.Groups["default"].Success && string.IsNullOrEmpty(getEnvironment(m.Groups["name"].Value)))
            .Select(m => m.Groups["name"].Value)
            .Distinct(StringComparer.Ordinal)];

    /// <summary>The names the value refers to, also in a default, that Autopilot never passes to a child process (ADR 0337).</summary>
    public static IReadOnlyList<string> NeverPassed(string value) =>
        [.. ReferenceStart().Matches(value).Select(m => m.Groups["name"].Value).Where(Process.ChildEnvironment.IsNeverPassed).Distinct(StringComparer.Ordinal)];

    /// <summary>The variable names a server's env block gets (names only, sorted).</summary>
    public static IReadOnlyList<string> NamesOf(McpServerSpec spec) =>
        [.. (spec.Env?.Keys ?? Enumerable.Empty<string>()).Concat(spec.Context?.Keys ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}
