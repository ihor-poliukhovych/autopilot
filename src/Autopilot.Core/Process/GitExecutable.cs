using System.Diagnostics;

namespace Autopilot.Core.Process;

/// <summary>
/// On Windows, Git for Windows puts <c>Git\cmd</c> on the PATH; its <c>git.exe</c> is a wrapper that starts
/// <c>Git\mingw64\bin\git.exe</c>, so every call made two processes (ADR 0265, D-126, issue #907). This finds the real
/// executable once per process. The child then gets what the wrapper set up for hooks and credential helpers:
/// <c>MSYSTEM=MINGW64</c>, and a PATH that starts with that install's <c>mingw64\bin</c> and <c>usr\bin</c> and the
/// user's <c>bin</c> folder. When it is not found, or off Windows, <see cref="ProgramPath"/> finds <c>git</c> on the PATH.
/// </summary>
public static class GitExecutable
{
    private static readonly Lazy<GitLocation?> Cached = new(() => Find(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("PATH"), File.Exists));

    private static readonly AsyncLocal<Action<ProcessStartInfo>?> Observer = new();

    /// <summary>The real git found for this process, or null when <c>git</c> from the PATH is used.</summary>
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
            // A relative folder depends on the current folder, which can be a repository: it never names the program.
            var folder = raw.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(folder) || !exists(Path.Combine(folder, "git.exe")))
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

    /// <summary>Starts a program, pointing a start of <c>git</c> at the real executable first (<see cref="Apply(ProcessStartInfo)"/>).</summary>
    public static System.Diagnostics.Process? Start(ProcessStartInfo info)
    {
        Apply(info);
        return ProcessStarter.Start(info);
    }

    /// <summary>Points a start of <c>git</c> at the real executable and sets up its environment. Other programs are untouched.</summary>
    public static void Apply(ProcessStartInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (!IsGit(info))
        {
            return;
        }

        Apply(info, Current);
        Observer.Value?.Invoke(info);
    }

    public static void Apply(ProcessStartInfo info, GitLocation? location)
    {
        ArgumentNullException.ThrowIfNull(info);

        // The file is checked at each start: git can be uninstalled or moved while this process runs.
        if (location is null || !IsGit(info) || !File.Exists(location.FileName))
        {
            return;
        }

        info.FileName = location.FileName;

        // The real git.exe sets these up itself only when MSYSTEM is not set, so they are set here in every case.
        var home = Home(info);
        IEnumerable<string> folders = home is null ? location.PathPrefix : [.. location.PathPrefix, Path.Combine(home, "bin")];
        var key = Key(info, "PATH");
        var existing = Value(info, "PATH");
        var prefix = string.Join(Path.PathSeparator, folders);
        info.Environment[key] = string.IsNullOrEmpty(existing) ? prefix : prefix + Path.PathSeparator + existing;
        info.Environment[Key(info, "MSYSTEM")] = "MINGW64";
    }

    /// <summary>For tests: reports every start of git made by the current flow of calls, on every system, until disposed.</summary>
    internal static IDisposable Observe(Action<ProcessStartInfo> onStart)
    {
        Observer.Value = onStart;
        return new Observation();
    }

    private static bool IsGit(ProcessStartInfo info) => string.Equals(info.FileName, "git", StringComparison.OrdinalIgnoreCase);

    // The home folder as the wrapper picks it.
    private static string? Home(ProcessStartInfo info) => HomeFolder(name => Value(info, name));

    /// <summary>
    /// The home folder as git finds it: <c>HOME</c>, then <c>HOMEDRIVE</c> with <c>HOMEPATH</c> (when that folder exists), then
    /// <c>USERPROFILE</c>. One method for the git wrapper and for the owner's global git files, on every system.
    /// </summary>
    public static string? HomeFolder(Func<string, string?> variable)
    {
        ArgumentNullException.ThrowIfNull(variable);
        var home = variable("HOME");
        if (!string.IsNullOrEmpty(home))
        {
            return home;
        }

        var drive = variable("HOMEDRIVE") + variable("HOMEPATH");
        return drive.Length > 0 && Directory.Exists(drive) ? drive : variable("USERPROFILE");
    }

    private static string Key(ProcessStartInfo info, string name) =>
        info.Environment.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;

    private static string? Value(ProcessStartInfo info, string name) =>
        info.Environment.TryGetValue(Key(info, name), out var value) ? value : null;

    private sealed class Observation : IDisposable
    {
        public void Dispose() => Observer.Value = null;
    }
}

/// <summary>The real git executable and the Git for Windows folders that go first on the child's PATH.</summary>
public sealed record GitLocation(string FileName, IReadOnlyList<string> PathPrefix);
