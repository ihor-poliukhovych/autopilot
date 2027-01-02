using System.Globalization;

namespace Autopilot.Core.Git;

/// <summary>
/// What <see cref="WorktreeSnapshot.RestoreAsync"/> did: the paths it undid, the paths that stayed changed and why, and the
/// folder with the earlier content of files that could not be put back (null when there are none).
/// </summary>
public sealed record WorktreeCleanup(IReadOnlyList<string> Undone, IReadOnlyList<string> Stayed, string? Why, string? Copies)
{
    private const int MaxNames = 10;

    /// <summary>One line for the log with at most ten names of each list, or null when there is nothing to say.</summary>
    public string? Line
    {
        get
        {
            string?[] parts =
            [
                Undone.Count > 0 ? "removed or restored: " + Names(Undone) : null,
                Stayed.Count > 0 ? "not undone, so the next commit may contain it: " + Names(Stayed) : null,
                Why is not null ? OneLine(Why) : null,
                Copies is not null ? "the earlier content is in " + OneLine(Copies) : null,
            ];
            var said = string.Join("; ", parts.Where(p => p is not null));
            return said.Length > 0 ? said : null;
        }
    }

    /// <summary>At most ten of the paths, each on one line.</summary>
    internal static string Names(IReadOnlyList<string> paths) =>
        string.Join(", ", paths.Take(MaxNames).Select(OneLine)) + (paths.Count > MaxNames ? $" and {paths.Count - MaxNames} more" : string.Empty);

    /// <summary>The text with its control characters escaped: a file name may contain a line break, which would start a line of its own.</summary>
    internal static string OneLine(string text) =>
        string.Concat(text.Select(c => c switch
        {
            '\n' => "\\n",
            '\r' => "\\r",
            _ when char.IsControl(c) || c is '\u2028' or '\u2029' => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
            _ => c.ToString(),
        }));
}
