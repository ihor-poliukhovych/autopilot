using System.Text.RegularExpressions;

namespace Autopilot.Core.Tasks;

/// <summary>
/// One save of the task edit page. A null part is left as it is. <see cref="SetParent"/> says that
/// <see cref="ParentNumber"/> is wanted even when null (null then clears the parent).
/// </summary>
public sealed record TaskSave(
    string? Title = null,
    string? Body = null,
    IEnumerable<string>? Labels = null,
    IReadOnlyList<string>? Paths = null,
    bool SetParent = false,
    int? ParentNumber = null,
    string? State = null,
    int? ExpectedVersion = null);

/// <summary>The stored version differs from the one the editor loaded. Nothing was changed.</summary>
public sealed class TaskVersionConflictException(int current, int yours)
    : Exception($"version {current} vs yours {yours}")
{
    public int CurrentVersion { get; } = current;

    public int YourVersion { get; } = yours;
}

/// <summary>Writes the <c>Paths:</c> line of a task text, the format <c>PoolTaskHints.PathsFrom</c> reads.</summary>
public static partial class TaskPaths
{
    /// <summary>The text without its Paths lines, followed by one Paths line when there are paths.</summary>
    public static string Apply(string? body, IEnumerable<string> paths)
    {
        var text = PathsLine().Replace(body ?? string.Empty, string.Empty).TrimEnd();
        var list = Globs(paths);
        if (list.Count == 0)
        {
            return text;
        }

        return (text.Length == 0 ? string.Empty : text + "\n\n") + "Paths: " + string.Join(", ", list);
    }

    /// <summary>
    /// Task 821: the written paths as real globs only, each read by <see cref="Pool.PoolTaskHints.GlobsFrom"/>, so a note
    /// such as <c>src/X (a.cs, b.cs)</c> never reaches a Paths line.
    /// </summary>
    public static IReadOnlyList<string> Globs(IEnumerable<string>? paths) =>
        [.. (paths ?? []).SelectMany(Pool.PoolTaskHints.GlobsFrom).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// Task 821: the text with its Paths lines rewritten as one line of real globs. A text without a Paths line is
    /// returned as it is.
    /// </summary>
    public static string Normalize(string? body)
    {
        var text = body ?? string.Empty;
        return PathsLine().IsMatch(text) ? Apply(text, Pool.PoolTaskHints.PathsFrom(text)) : text;
    }

    [GeneratedRegex(@"^[ \t]*Paths[ \t]*:.*(\r?\n|$)", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex PathsLine();
}
