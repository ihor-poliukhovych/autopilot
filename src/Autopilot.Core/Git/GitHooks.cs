using System.Globalization;

namespace Autopilot.Core.Git;

/// <summary>
/// Switches git features that start a program off for one git process (ADR 0326). The settings go through
/// <c>GIT_CONFIG_COUNT</c> / <c>GIT_CONFIG_KEY_n</c> / <c>GIT_CONFIG_VALUE_n</c>, which beat every config file, so the
/// argument list of a call stays as it was. <c>core.fsmonitor</c> is always off: it names a program git would start on
/// <c>add</c> and <c>status</c>. <c>core.hooksPath</c> points to an empty folder when hooks must not run.
/// </summary>
public static class GitHooks
{
    private static readonly Lazy<string> EmptyFolder = new(MakeEmptyFolder);

    /// <summary>An empty folder, new for each process: with <c>core.hooksPath</c> pointing at it no hook runs.</summary>
    public static string EmptyHooksFolder => EmptyFolder.Value;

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
            Add("core.hooksPath", EmptyHooksFolder);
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

    private static string MakeEmptyFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-nohooks", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A path that does not exist holds no hooks either.
        }

        return folder;
    }
}
