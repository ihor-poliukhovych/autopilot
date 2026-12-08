using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Workspace;

/// <summary>
/// One Claude Code sign-in: a name and its own config folder (<c>CLAUDE_CONFIG_DIR</c>). A null folder is the default
/// sign-in of the computer. Holds no token: the login itself stays in the folder (ADR 0074).
/// </summary>
public sealed record ClaudeSignIn(string Name, string? ConfigFolder)
{
    /// <summary>The name of the sign-in used when none was added.</summary>
    public const string DefaultName = "default";

    /// <summary>The one sign-in that is used when the list is empty: the default folder, as before.</summary>
    public static ClaudeSignIn Default { get; } = new(DefaultName, null);
}

/// <summary>
/// The workspace list of Claude Code sign-ins (ADR 0074), kept in the workspace settings. An empty list means one
/// sign-in with the default folder, so a workspace that adds none behaves as before.
/// </summary>
public sealed partial class ClaudeSignIns(WorkspaceSettings settings)
{
    /// <summary>The workspace setting that holds the list as JSON.</summary>
    public const string SettingName = "claude.signIns";

    /// <summary>The added sign-ins only, in the order they were added.</summary>
    public IReadOnlyList<ClaudeSignIn> Configured()
    {
        if (settings.Get(SettingName) is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<ClaudeSignIn>>(json)?.Where(s => s.ConfigFolder is not null).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The sign-ins in use: the added ones, or the default one when none was added.</summary>
    public IReadOnlyList<ClaudeSignIn> List() => Configured() is { Count: > 0 } added ? added : [ClaudeSignIn.Default];

    /// <summary>Adds a sign-in with its own config folder. Throws <see cref="ArgumentException"/> with a sentence a person can act on.</summary>
    public ClaudeSignIn Add(string name, string configFolder)
    {
        name = (name ?? string.Empty).Trim();
        if (!NamePattern().IsMatch(name))
        {
            throw new ArgumentException("A sign-in name is 1 to 32 characters: lower-case letters, digits and '-', starting with a letter or digit.");
        }

        if (name == ClaudeSignIn.DefaultName)
        {
            throw new ArgumentException("\"default\" is the name of the sign-in that is used when none is added. Pick another name.");
        }

        if (string.IsNullOrWhiteSpace(configFolder) || !Path.IsPathFullyQualified(configFolder))
        {
            throw new ArgumentException("The config folder must be a full path, for example C:\\Users\\me\\.claude-work or /home/me/.claude-work.");
        }

        var folder = Path.GetFullPath(configFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var current = Configured().ToList();
        if (current.Any(s => s.Name == name))
        {
            throw new ArgumentException($"There is already a sign-in named \"{name}\".");
        }

        if (current.FirstOrDefault(s => SameFolder(s.ConfigFolder, folder)) is { } other)
        {
            throw new ArgumentException($"The folder {folder} is already the sign-in \"{other.Name}\". Two sign-ins need two folders.");
        }

        var added = new ClaudeSignIn(name, folder);
        current.Add(added);
        settings.Set(SettingName, JsonSerializer.Serialize(current));
        return added;
    }

    /// <summary>Removes a sign-in by name; its folder and login are left as they are. False when there is none of that name.</summary>
    public bool Remove(string name)
    {
        var current = Configured().ToList();
        if (current.RemoveAll(s => s.Name == (name ?? string.Empty).Trim()) == 0)
        {
            return false;
        }

        if (current.Count == 0)
        {
            settings.Remove(SettingName);
        }
        else
        {
            settings.Set(SettingName, JsonSerializer.Serialize(current));
        }

        return true;
    }

    private static bool SameFolder(string? a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex NamePattern();
}
