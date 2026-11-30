using System.Text.RegularExpressions;
using Autopilot.Core.Models;

namespace Autopilot.Core.Config;

/// <summary>
/// The check of a role model id when the settings page saves it (roles.*.model, pool.master.model). Null or empty
/// means the claude CLI's default. Any id from <see cref="KnownModels"/> is accepted; another id must be at most
/// <see cref="MaxLength"/> characters of letters, digits, '.', '-' and '_'.
/// </summary>
public static partial class ModelIds
{
    public const int MaxLength = 100;

    /// <summary>The config keys the settings page writes, in the order it shows them.</summary>
    public static IReadOnlyList<string> Keys { get; } =
        ["roles.triage.model", "roles.implementer.model", "roles.reviewer.model", "pool.master.model"];

    public static bool IsValid(string? model) =>
        string.IsNullOrEmpty(model) || KnownModels.Default.IsKnown(model) || OtherPattern().IsMatch(model);

    /// <summary>The problem of one value, naming the key and the allowed form; null when it is valid.</summary>
    public static string? Problem(string key, string? model) =>
        IsValid(model)
            ? null
            : $"{key} is \"{model}\". Choose Default, one of {string.Join(", ", KnownModels.Default.Ids)}, or another id of 1 to {MaxLength} letters, digits, '.', '-' or '_' without spaces.";

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex OtherPattern();
}
