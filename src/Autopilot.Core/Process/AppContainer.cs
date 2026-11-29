using System.Runtime.InteropServices;

namespace Autopilot.Core.Process;

/// <summary>
/// Finds out whether this process runs inside a packaged (MSIX) app, such as the Claude desktop app. There
/// Windows redirects %LOCALAPPDATA% to <c>Packages\&lt;name&gt;\LocalCache\Local</c>, while child processes
/// (build, tests, git) may see the real folder, so files the pool puts under %LOCALAPPDATA% can seem missing.
/// </summary>
public static class AppContainer
{
    /// <summary>Name of the doctor check.</summary>
    public const string CheckName = "app container";

    /// <summary>What happens when the process runs inside an app container (doctor detail and run log).</summary>
    public const string WarningDetail =
        "Autopilot runs inside a packaged app (an app container): %LOCALAPPDATA% is redirected, so builds and git in pool worktrees may fail with \"Could not find a part of the path\".";

    /// <summary>How to get out of it (doctor fix and run log).</summary>
    public const string WarningFix =
        "Start the pool from a normal terminal or a scheduled task, not from inside a packaged app such as the Claude desktop app.";

    /// <summary>The one line the run log gets.</summary>
    public const string RunLogWarning = WarningDetail + " " + WarningFix;

    /// <summary>The status the Pool page shows for a run that started inside an app container.</summary>
    public const string PoolStatus = "started inside an app container: builds may fail";

    /// <summary>
    /// True when <paramref name="localAppData"/> is a redirected per-package folder (it contains both
    /// <c>\Packages\</c> and <c>\LocalCache\Local</c>, in any case, with either slash), or when the process has a
    /// package identity. Pure: no Windows API is called.
    /// </summary>
    public static bool IsRedirected(string? localAppData, bool hasPackageIdentity = false)
    {
        if (hasPackageIdentity)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(localAppData))
        {
            return false;
        }

        var path = localAppData.Replace('/', '\\');
        return path.Contains(@"\Packages\", StringComparison.OrdinalIgnoreCase)
            && path.Contains(@"\LocalCache\Local", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Checks the real process: its %LOCALAPPDATA% folder and, on Windows, its package identity.</summary>
    public static bool Detect()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return IsRedirected(localAppData, HasPackageIdentity());
    }

    /// <summary>True when the process has a package identity. False on other systems and when the check cannot run.</summary>
    public static bool HasPackageIdentity()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(8))
        {
            return false;
        }

        try
        {
            var length = 0;
            return NativeMethods.GetCurrentPackageFullName(ref length, IntPtr.Zero) != NativeMethods.AppModelErrorNoPackage;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static class NativeMethods
    {
        public const int AppModelErrorNoPackage = 15700;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int GetCurrentPackageFullName(ref int packageFullNameLength, IntPtr packageFullName);
    }
}
