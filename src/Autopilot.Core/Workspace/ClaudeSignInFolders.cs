namespace Autopilot.Core.Workspace;

/// <summary>
/// Where the sign-ins that the UI adds keep their Claude Code config folder, and the one place a config folder is ever
/// deleted (task 850, ADR 0074). A folder is deleted only when it lies inside the sign-ins root of the workspace; the
/// default folder, the folder of this process and any folder a person gave by hand (<c>autopilot sign-in add</c>) are never deleted.
/// </summary>
public sealed class ClaudeSignInFolders(Workspace workspace, Func<string?>? processConfigFolder = null)
{
    /// <summary>The folder name under the workspace root that holds one subfolder per added sign-in.</summary>
    public const string RootName = "claude-sign-ins";

    /// <summary>The sign-ins root: <c>&lt;workspace&gt;/claude-sign-ins</c>.</summary>
    public string Root => Path.Combine(workspace.Root, RootName);

    /// <summary>The folder a sign-in of that name gets. The name was checked by <see cref="ClaudeSignIns.Add"/>; this checks it again.</summary>
    public string FolderFor(string name)
    {
        if (!ClaudeSignIns.IsValidName(name))
        {
            throw new ArgumentException("A sign-in name is 1 to 32 characters: lower-case letters, digits and '-', starting with a letter or digit.");
        }

        return Path.Combine(Root, name);
    }

    /// <summary>The first free name of the form <c>account-N</c> among <paramref name="taken"/> (and the default name).</summary>
    public static string NextName(IEnumerable<string> taken)
    {
        var used = taken.ToHashSet(StringComparer.Ordinal);
        for (var n = 1; ; n++)
        {
            var name = $"account-{n}";
            if (!used.Contains(name))
            {
                return name;
            }
        }
    }

    /// <summary>True when <paramref name="folder"/> is strictly inside the sign-ins root (not the root itself, not a sibling that shares a prefix).</summary>
    public bool IsOwned(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
        {
            return false;
        }

        var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, Comparison) && full.Length > root.Length;
    }

    /// <summary>
    /// Deletes the config folder of a removed sign-in, but only when it is inside the sign-ins root, is not the config folder
    /// of this process and is not a link (a link could lead anywhere). Returns false, and deletes nothing, otherwise.
    /// </summary>
    public bool TryDelete(string? folder)
    {
        if (!IsOwned(folder) || IsProcessFolder(folder!))
        {
            return false;
        }

        var full = Path.GetFullPath(folder!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var info = new DirectoryInfo(full);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null || HasLinkAbove(info))
        {
            return false;
        }

        try
        {
            info.Delete(recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool IsProcessFolder(string folder)
    {
        var process = (processConfigFolder ?? DefaultProcessFolder)();
        return process is { Length: > 0 }
            && string.Equals(Path.GetFullPath(process).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Comparison);
    }

    // A link between the root and the folder would let a delete leave the root.
    private bool HasLinkAbove(DirectoryInfo folder)
    {
        var root = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        for (var parent = folder.Parent; parent is not null && !string.Equals(parent.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), root, Comparison); parent = parent.Parent)
        {
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }
        }

        return false;
    }

    private static string? DefaultProcessFolder() =>
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } moved
            ? moved
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
