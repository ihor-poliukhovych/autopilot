using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Autopilot.Core.Process;

/// <summary>
/// Turns the name of a program (<c>git</c>, <c>gh</c>, <c>dotnet</c>) into the full path that is started (ADR 0338). Only the
/// folders of this process's PATH that are full paths are searched, so what is started does not depend on the current folder.
/// A name with a folder in it is a choice of the person who wrote it and is left as it is.
/// </summary>
/// <remarks>
/// It is the PATH of this process, also when the child gets a PATH of its own: that is what .NET searches. Nothing is
/// remembered: PATH and the installed programs may change while the site runs, and a search costs a few file checks.
/// </remarks>
public static class ProgramPath
{
    // What Windows itself can start from a full path; other PATHEXT entries (.js, .vbs) need a program of their own.
    private static readonly string[] BatchExtensions = [".bat", ".cmd"];
    private static readonly string[] StartableExtensions = [".com", .. BatchExtensions];

    private const int FileNotFound = 2; // the same number on Windows and Unix
    private const int ExecuteAccess = 1;

    /// <summary>Points a start by name at the full path of the program.</summary>
    /// <exception cref="Win32Exception">The program was not found: the error a start of a missing program gives.</exception>
    public static void Apply(ProcessStartInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var name = info.FileName;
        if (!IsName(name, OperatingSystem.IsWindows()))
        {
            return;
        }

        var path = Find(name) ?? throw new Win32Exception(FileNotFound, $"the program '{name}' was not found in the folders of the PATH.");
        if (IsUnsafeForBatch(name, path, info.ArgumentList))
        {
            throw new Win32Exception(FileNotFound,
                $"the program '{name}' was found only as the batch file {path}, which cannot take these arguments safely. Install it as an .exe.");
        }

        info.FileName = path;
        if (HidesCurrentFolder(OperatingSystem.IsWindows(), info.UseShellExecute, path))
        {
            info.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        }
    }

    /// <summary>The full path of the program this computer starts for <paramref name="name"/>; null when there is none.</summary>
    /// <param name="name">A name with no folder in it.</param>
    /// <param name="asShell">True for the program a shell would start; see the other overload.</param>
    public static string? Find(string name, bool asShell = false)
    {
        var windows = OperatingSystem.IsWindows();
        // Windows looks in its own folders before the PATH.
        string[] first = windows ? [Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows)] : [];
        return Find(name, Environment.GetEnvironmentVariable("PATH"), Environment.GetEnvironmentVariable("PATHEXT"), windows, IsProgram, first, asShell);
    }

    /// <summary>The search for given values, so both systems can be tested on either.</summary>
    /// <param name="name">A name with no folder in it.</param>
    /// <param name="path">The PATH value.</param>
    /// <param name="pathExt">The PATHEXT value (Windows).</param>
    /// <param name="windows">Which system's rules to use.</param>
    /// <param name="isProgram">Whether a file can be started.</param>
    /// <param name="first">Folders that are searched before the PATH.</param>
    /// <param name="asShell">
    /// Windows only. A direct start takes an .exe anywhere before a batch file; <c>cmd.exe</c> takes the first folder of the PATH that has
    /// any of them, so the shim of a version manager wins over an .exe in a later folder.
    /// </param>
    public static string? Find(string name, string? path, string? pathExt, bool windows, Func<string, bool> isProgram, IEnumerable<string>? first = null, bool asShell = false)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(isProgram);
        if (!IsName(name, windows))
        {
            return null;
        }

        string[] folders = [.. first ?? [], .. Folders(path, windows)];
        if (!windows)
        {
            return folders.Select(f => Join(f, name, '/')).FirstOrDefault(isProgram);
        }

        // An .exe anywhere wins over a batch file that comes earlier: it is the one Windows starts for a plain name.
        string[] exact = name.Contains('.', StringComparison.Ordinal) ? [name, name + ".exe"] : [name + ".exe"];
        string[] others = [.. Extensions(pathExt).Select(e => name + e)];
        if (asShell)
        {
            return folders.SelectMany(f => exact.Concat(others).Select(n => Join(f, n, '\\'))).FirstOrDefault(isProgram);
        }

        return folders.SelectMany(f => exact.Select(n => Join(f, n, '\\')))
            .Concat(folders.SelectMany(f => others.Select(n => Join(f, n, '\\'))))
            .FirstOrDefault(isProgram);
    }

    /// <summary>The folders of a PATH value that are full paths. An empty entry, "." and any other relative one mean the current folder and are left out.</summary>
    public static IEnumerable<string> Folders(string? path, bool windows) =>
        (path ?? string.Empty).Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Trim('"'))
            .Where(f => IsFull(f, windows));

    /// <summary>
    /// A program a project names by a relative path (<c>./scripts/check.sh</c>) as the file in the project's folder, also when it is
    /// not there: the start then fails with that path. Anything else stays as written.
    /// </summary>
    public static string InFolder(string fileName, string folder)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        if (fileName.Length == 0 || IsName(fileName, OperatingSystem.IsWindows()) || Path.IsPathRooted(fileName))
        {
            return fileName;
        }

        return Path.GetFullPath(fileName, Path.GetFullPath(folder));
    }

    // cmd.exe reads the command line of a batch file by its own rules, so these characters could end an argument. A name written
    // with its extension is the person's choice of a batch file, as before.
    internal static bool IsUnsafeForBatch(string name, string path, IEnumerable<string> arguments) =>
        IsBatch(path) && !IsBatch(name)
        && arguments.Any(a => a.AsSpan().IndexOfAny("\"%&|<>^!\r\n") >= 0);

    /// <summary>
    /// True when <c>cmd.exe</c> runs the file and can be told to look up the names in it without the current folder. A start through the
    /// Windows shell takes no environment. What the batch file starts inherits the setting.
    /// </summary>
    public static bool HidesCurrentFolder(bool windows, bool useShellExecute, string path) => windows && !useShellExecute && IsBatch(path);

    private static bool IsBatch(string file) => BatchExtensions.Any(e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    private static bool IsName(string name, bool windows) =>
        name.Length > 0 && !name.Contains('/', StringComparison.Ordinal) && !(windows && name.AsSpan().IndexOfAny('\\', ':') >= 0);

    private static IEnumerable<string> Extensions(string? pathExt) =>
        string.IsNullOrWhiteSpace(pathExt)
            ? StartableExtensions
            : pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(e => StartableExtensions.Contains(e, StringComparer.OrdinalIgnoreCase));

    private static bool IsFull(string folder, bool windows) => windows
        ? folder.StartsWith(@"\\", StringComparison.Ordinal) || (folder.Length > 2 && char.IsAsciiLetter(folder[0]) && folder[1] == ':' && folder[2] is '\\' or '/')
        : folder.StartsWith('/');

    private static string Join(string folder, string name, char separator) =>
        folder.EndsWith('/') || folder.EndsWith(separator) ? folder + name : folder + separator + name;

    // A folder of that name, and on Unix a file this user may not execute, is passed over as a shell does.
    private static bool IsProgram(string file) => File.Exists(file) && (OperatingSystem.IsWindows() || access(file, ExecuteAccess) == 0);

    [DllImport("libc", SetLastError = true)]
    private static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
}
