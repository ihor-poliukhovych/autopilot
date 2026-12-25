using System.Diagnostics;

namespace Autopilot.Core.Process;

/// <summary>
/// On Windows, Git for Windows puts <c>Git\cmd</c> on the PATH; its <c>git.exe</c> is a wrapper that starts
/// <c>Git\mingw64\bin\git.exe</c>, so every call made two processes (ADR 0265, D-126, issue #907). This finds the real
/// executable once per process. The child's PATH then starts with that install's <c>mingw64\bin</c> and <c>usr\bin</c>,
/// which is what the wrapper set up for hooks and credential helpers. When it is not found, or off Windows, <c>git</c>
/// from the PATH is started as before.
/// </summary>
public static class GitExecutable
{
    private static readonly Lazy<GitLocation?> Cached = new(() => Find(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("PATH"), File.Exists));

    /// <summary>The real git of this process, or null when <c>git</c> from the PATH is used.</summary>
    public static GitLocation? Current => Cached.Value;

    /// <summary>The real git for a PATH value and a file check; null when the layout is not Git for Windows' own.</summary>
    public static GitLocation? Find(bool windows, string? path, Func<string, bool> exists)
    {
        if (!windows || string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var raw in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = raw.Trim().Trim('"');
            if (folder.Length == 0 || !exists(Path.Combine(folder, "git.exe")))
            {
                continue;
            }

            // The first git.exe on the PATH decides, as it does for a normal start.
            var trimmed = folder.TrimEnd('\\', '/');
            if (!string.Equals(Path.GetFileName(trimmed), "cmd", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileName(Path.GetDirectoryName(trimmed)), "Git", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var root = Path.GetDirectoryName(trimmed)!;
            var mingw = Path.Combine(root, "mingw64", "bin");
            var real = Path.Combine(mingw, "git.exe");
            return exists(real) ? new GitLocation(real, [mingw, Path.Combine(root, "usr", "bin")]) : null;
        }

        return null;
    }

    /// <summary>Points a start of <c>git</c> at the real executable and puts its folders first on the PATH. Other programs are untouched.</summary>
    public static void Apply(ProcessStartInfo info) => Apply(info, Current);

    public static void Apply(ProcessStartInfo info, GitLocation? location)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (location is null || !string.Equals(info.FileName, "git", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        info.FileName = location.FileName;
        var key = info.Environment.Keys.FirstOrDefault(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
        var existing = info.Environment.TryGetValue(key, out var value) ? value : null;
        var prefix = string.Join(Path.PathSeparator, location.PathPrefix);
        info.Environment[key] = string.IsNullOrEmpty(existing) ? prefix : prefix + Path.PathSeparator + existing;
    }
}

/// <summary>The real git executable and the folders that go first on the child's PATH.</summary>
public sealed record GitLocation(string FileName, IReadOnlyList<string> PathPrefix);
