namespace Autopilot.Core.Process;

/// <summary>
/// A per-run fake profile folder for the children that run the project's build, test and gate commands (ADR 0187). Code the
/// agent wrote runs in them, so they must not find the person's stored sign-ins by following <c>%USERPROFILE%</c>,
/// <c>$HOME</c>, <c>%APPDATA%</c> or <c>%LOCALAPPDATA%</c> (CLI tokens, git credential files, NuGet feed passwords).
/// <c>NUGET_PACKAGES</c> and <c>DOTNET_CLI_HOME</c> stay on the real folders unless the environment already names them,
/// so a restore still finds the package cache. Claude Code does not use this: the agent keeps its real profile and its sign-in.
/// </summary>
public sealed class ChildProfile : IDisposable
{
    /// <summary>The variables that are pointed at the fake folder.</summary>
    public static IReadOnlyList<string> ProfileVariables { get; } = ["USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA"];

    /// <summary>Variables of the same family that would still lead into the person's folders and are removed.</summary>
    private static readonly string[] Removed = ["HOMEDRIVE", "HOMEPATH", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME"];

    private ChildProfile(string folder) => Folder = folder;

    /// <summary>The fake profile folder of this run.</summary>
    public string Folder { get; }

    /// <summary>
    /// Creates the folder under <paramref name="parent"/> (default: the system temp folder) and changes
    /// <paramref name="environment"/> in place: the profile variables point into it, and the package cache and the dotnet
    /// home keep the person's real folders. Call after <see cref="ChildEnvironment.Apply"/>, so the real values are still known.
    /// </summary>
    public static ChildProfile Apply(IDictionary<string, string?> environment, string? parent = null, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var realHome = Get(environment, OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME") ?? Get(environment, "HOME") ?? Get(environment, "USERPROFILE");

        var folder = Path.Combine(parent ?? Path.GetTempPath(), "autopilot-profiles", Guid.NewGuid().ToString("N"));
        var roaming = Path.Combine(folder, "AppData", "Roaming");
        var local = Path.Combine(folder, "AppData", "Local");
        Directory.CreateDirectory(roaming);
        Directory.CreateDirectory(local);

        // Pinned before the profile moves, so a restore reads the real cache and the dotnet CLI keeps its real home.
        if (realHome is not null)
        {
            Pin(environment, "NUGET_PACKAGES", Path.Combine(realHome, ".nuget", "packages"));
            Pin(environment, "DOTNET_CLI_HOME", realHome);
        }

        // Nx 24 keeps its cache and task database in $HOME/.nx/<workspace id>, so every checkout of a run would share one
        // database through the fake profile. A folder inside the checkout gives each checkout its own; a set value wins.
        // It is .nx/workspace-data, which Nx's default .gitignore lists, so the files are never committed.
        if (!string.IsNullOrEmpty(workingDirectory) && File.Exists(Path.Combine(workingDirectory, "nx.json")))
        {
            Pin(environment, "NX_WORKSPACE_DATA_DIRECTORY", Path.Combine(workingDirectory, ".nx", "workspace-data"));
        }

        Set(environment, "USERPROFILE", folder);
        Set(environment, "HOME", folder);
        Set(environment, "APPDATA", roaming);
        Set(environment, "LOCALAPPDATA", local);
        foreach (var name in Removed)
        {
            Remove(environment, name);
        }

        return new ChildProfile(folder);
    }

    /// <summary>Deletes the fake folder. Never throws: a folder that stays behind is only a temp folder.</summary>
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Folder))
            {
                Directory.Delete(Folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the system's temp cleanup.
        }
    }

    private static string? Get(IDictionary<string, string?> environment, string name) =>
        environment.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)) is { Value: { Length: > 0 } value } ? value : null;

    private static void Set(IDictionary<string, string?> environment, string name, string value)
    {
        Remove(environment, name);
        environment[name] = value;
    }

    private static void Remove(IDictionary<string, string?> environment, string name)
    {
        foreach (var key in environment.Keys.Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            environment.Remove(key);
        }
    }

    private static void Pin(IDictionary<string, string?> environment, string name, string value)
    {
        if (Get(environment, name) is null)
        {
            Set(environment, name, value);
        }
    }
}
