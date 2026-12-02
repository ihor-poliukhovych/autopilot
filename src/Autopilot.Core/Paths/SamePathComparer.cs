namespace Autopilot.Core.Paths;

/// <summary>
/// Compares two folder paths as the same place, even when one of them goes through a symbolic link
/// (on macOS the temp folder is /var/..., which is a link to /private/var/..., and git reports the second form).
/// </summary>
public static class SamePathComparer
{
    public static bool Same(string a, string b) => string.Equals(
        Canonical(a),
        Canonical(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The full path without a trailing separator, with every symbolic link in it resolved.</summary>
    public static string Canonical(string path)
    {
        var full = TrimmedOrRoot(Path.GetFullPath(path));
        try
        {
            return Resolve(full, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return full;
        }
    }

    private static string Resolve(string full, int depth)
    {
        var info = new DirectoryInfo(full);
        var parent = info.Parent;
        if (parent is null || depth > 64)
        {
            return full;
        }

        var resolvedParent = Resolve(TrimmedOrRoot(parent.FullName), depth + 1);
        var current = Path.Combine(resolvedParent, info.Name);
        var target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true);
        // The target itself can go through a link (a link made from /var/... points into /var, not /private/var).
        return target is null ? current : Resolve(TrimmedOrRoot(target.FullName), depth + 1);
    }

    private static string TrimmedOrRoot(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        return trimmed.Length > 0 && !trimmed.EndsWith(':') ? trimmed : path;
    }
}
