using System.Text.RegularExpressions;
using Autopilot.Core.Process;

namespace Autopilot.Core.Mcp;

/// <summary>
/// The <c>env</c> block of a project MCP server (ADR 0245). Autopilot expands <c>${VAR}</c> and <c>${VAR:-default}</c> from its own
/// environment when it writes the run's mcp.json. An unset <c>${VAR}</c> without a default expands to an empty string (the name stays
/// in the entry, so the server sees an empty variable, not the inherited one). A literal value is copied as written. A name that
/// Autopilot never passes to a child (<see cref="ChildEnvironment.NeverPassedPrefixes"/>) counts as unset (ADR 0337).
/// </summary>
public static partial class McpEnvironment
{
    [GeneratedRegex(@"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?::-(?<default>[^}]*))?\}")]
    private static partial Regex Reference();

    private static string? Value(string name, Func<string, string?> getEnvironment) =>
        ChildEnvironment.IsNeverPassed(name) ? null : getEnvironment(name);

    /// <summary>The value with every reference replaced; a name that is unset or empty takes its default, else empty.</summary>
    public static string Expand(string value, Func<string, string?> getEnvironment) =>
        Reference().Replace(value, m =>
        {
            var set = Value(m.Groups["name"].Value, getEnvironment);
            if (!string.IsNullOrEmpty(set))
            {
                return set;
            }

            return m.Groups["default"].Success ? m.Groups["default"].Value : string.Empty;
        });

    /// <summary>The names the value refers to that are not set (or empty) and have no default.</summary>
    public static IReadOnlyList<string> Unset(string value, Func<string, string?> getEnvironment) =>
        [.. Reference().Matches(value)
            .Where(m => !m.Groups["default"].Success && string.IsNullOrEmpty(Value(m.Groups["name"].Value, getEnvironment)))
            .Select(m => m.Groups["name"].Value)
            .Distinct(StringComparer.Ordinal)];

    /// <summary>The variable names a server's env block gets (names only, sorted).</summary>
    public static IReadOnlyList<string> NamesOf(McpServerSpec spec) =>
        [.. (spec.Env?.Keys ?? Enumerable.Empty<string>()).Concat(spec.Context?.Keys ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}
