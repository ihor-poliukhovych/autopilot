using System.Globalization;
using Autopilot.Core.Config;

namespace Autopilot.Core.Git;

/// <summary>
/// Switches git features that start a program off for one git process (ADR 0327). The settings go through
/// <c>GIT_CONFIG_COUNT</c> / <c>GIT_CONFIG_KEY_n</c> / <c>GIT_CONFIG_VALUE_n</c>, which beat every config file, so the
/// argument list of a call stays as it was. <c>core.fsmonitor</c> is always off: it names a program git would start on
/// <c>add</c> and <c>status</c>. <c>core.hooksPath</c> points to an empty folder when hooks must not run.
/// </summary>
public static class GitHooks
{
    private static readonly object Gate = new();
    private static string? _folder;

    /// <summary>
    /// The one rule that switches hooks off for the harness's own commits: <c>sandbox.runAs</c> is set, so a repository hook
    /// must not run as the owner. Every caller that builds a <see cref="GitClient"/> asks here.
    /// </summary>
    public static bool OffFor(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return !string.IsNullOrWhiteSpace(config.Sandbox?.RunAs);
    }

    /// <summary>
    /// An empty folder that only the owner can write to (mode 700 on Unix, the user's own temp folder on Windows). It is
    /// looked at before every use: when anything was put into it, or it is gone, a new folder is made. A hook planted in the
    /// old one by a process of the same user never runs.
    /// </summary>
    public static string EmptyHooksFolder()
    {
        lock (Gate)
        {
            if (_folder is not null && IsEmptyFolder(_folder))
            {
                return _folder;
            }

            _folder = MakeEmptyFolder();
            return _folder;
        }
    }

    /// <summary>
    /// Adds the settings to <paramref name="environment"/> after any entry already counted there. With
    /// <paramref name="inheritCount"/> an entry count of this process's own environment is continued as well.
    /// </summary>
    public static void Configure(IDictionary<string, string?> environment, bool hooksOff, bool inheritCount = true)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var count = 0;
        var known = environment.TryGetValue("GIT_CONFIG_COUNT", out var value)
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out count);
        if (!known)
        {
            count = 0;
            if (inheritCount && int.TryParse(Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"), NumberStyles.None, CultureInfo.InvariantCulture, out var inherited))
            {
                count = inherited;
            }
        }

        void Add(string key, string setting)
        {
            var n = count.ToString(CultureInfo.InvariantCulture);
            environment["GIT_CONFIG_KEY_" + n] = key;
            environment["GIT_CONFIG_VALUE_" + n] = setting;
            count++;
        }

        Add("core.fsmonitor", "false");
        if (hooksOff)
        {
            Add("core.hooksPath", EmptyHooksFolder());
        }

        environment["GIT_CONFIG_COUNT"] = count.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The environment of a git call that must run no hook and no fsmonitor program (a push, a branch rename).</summary>
    public static Dictionary<string, string?> OffEnvironment()
    {
        var environment = new Dictionary<string, string?>();
        Configure(environment, hooksOff: true);
        return environment;
    }

    private static bool IsEmptyFolder(string folder)
    {
        try
        {
            return Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string MakeEmptyFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-nohooks-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder);
            }
            else
            {
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A path that does not exist holds no hooks either, and its random name cannot be guessed.
        }

        return folder;
    }
}
