using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

/// <summary>What the setup step did: it was not configured, skipped by the cache, or ran with a result.</summary>
public sealed record SetupOutcome(bool Configured, bool Skipped, ProcessResult? Result, string Key)
{
    public bool Ok => !Configured || Skipped || Result is { Succeeded: true };

    public static SetupOutcome NotConfigured { get; } = new(false, false, null, string.Empty);
}

/// <summary>
/// The setup command of <c>commands.setup</c>, shared by the gate, the wizard check and the pool post-merge
/// check. It is skipped when the cache holds a success for the same key: the hash of the lock file or manifest
/// plus the setup command. A changed lock file or command gives a new key, so setup runs again.
/// </summary>
public static class SetupStep
{
    /// <summary>Lock files first, then manifests; every one that exists goes into the key.</summary>
    public static readonly IReadOnlyList<string> KeyFiles =
    [
        "package-lock.json", "npm-shrinkwrap.json", "pnpm-lock.yaml", "yarn.lock", "bun.lock", "bun.lockb",
        "poetry.lock", "uv.lock", "Pipfile.lock", "requirements.txt", "requirements-dev.txt", "pyproject.toml",
        "setup.py", "setup.cfg", "go.sum", "Cargo.lock", "Gemfile.lock", "composer.lock",
    ];

    public static string Key(string checkoutPath, string setupCommand)
    {
        using var hash = SHA256.Create();
        var text = new StringBuilder("setup:").Append(setupCommand.Trim()).Append('\n');
        foreach (var name in KeyFiles)
        {
            var file = Path.Combine(checkoutPath, name);
            if (File.Exists(file))
            {
                text.Append(name).Append('=').Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))).Append('\n');
            }
        }

        return Convert.ToHexString(hash.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())))[..32].ToLowerInvariant();
    }

    public static async Task<SetupOutcome> RunAsync(
        string? setupCommand,
        string checkoutPath,
        string? cacheFolder,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string?>? environment,
        IReadOnlyList<string>? passEnvironment,
        CancellationToken ct,
        Func<string, string, TimeSpan, CancellationToken, Task<ProcessResult>>? run = null)
    {
        if (string.IsNullOrWhiteSpace(setupCommand))
        {
            return SetupOutcome.NotConfigured;
        }

        var key = Key(checkoutPath, setupCommand);
        var marker = cacheFolder is null ? null : Path.Combine(cacheFolder, key + ".ok");
        if (marker is not null && File.Exists(marker) && HoldsResult(marker, checkoutPath))
        {
            return new SetupOutcome(true, true, null, key);
        }

        var result = run is null
            ? await ShellRunner.RunAsync(setupCommand, checkoutPath, timeout, environment, ct, passEnvironment, isolateProfile: false).ConfigureAwait(false)
            : await run(setupCommand, checkoutPath, timeout, ct).ConfigureAwait(false);
        if (result.Succeeded && marker is not null)
        {
            try
            {
                Directory.CreateDirectory(cacheFolder!);
                await File.WriteAllLinesAsync(marker, InstallFolders(checkoutPath).Prepend(MarkerVersion), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A cache that cannot be written only means setup runs again next time.
            }
        }

        return new SetupOutcome(true, false, result, key);
    }

    private static readonly string[] InstallFolderNames = [".venv", "venv", "node_modules"];

    private static readonly string[] SkippedFolderNames = [".git", "bin", "obj"];

    /// <summary>First line of a marker written by this version; an older marker has no such line.</summary>
    private const string MarkerVersion = "#v2";

    private const int MaxInstallDepth = 6;

    /// <summary>
    /// The install folders (virtual environment, node_modules) a successful setup left inside the checkout, at any
    /// depth up to <see cref="MaxInstallDepth"/> folders. They are recorded in the cache marker: a setup that
    /// installs inside the checkout is only skipped while the checkout still holds them, so a new checkout always
    /// runs setup.
    /// </summary>
    private static List<string> InstallFolders(string checkoutPath)
    {
        var found = new List<string>();
        try
        {
            Scan(checkoutPath, string.Empty, 0, found);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable folders only mean fewer recorded folders.
        }

        return found;
    }

    private static void Scan(string folder, string relative, int depth, List<string> found)
    {
        foreach (var sub in Directory.EnumerateDirectories(folder))
        {
            var name = Path.GetFileName(sub);
            var path = relative.Length == 0 ? name : relative + "/" + name;
            if (InstallFolderNames.Contains(name))
            {
                found.Add(path);
            }
            else if (depth < MaxInstallDepth && !SkippedFolderNames.Contains(name) && !name.StartsWith('.'))
            {
                Scan(sub, path, depth + 1, found);
            }
        }
    }

    private static bool HoldsResult(string marker, string checkoutPath)
    {
        try
        {
            var lines = File.ReadAllLines(marker).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
            var versioned = lines.Count > 0 && lines[0] == MarkerVersion;
            var folders = lines.Where(l => l != MarkerVersion).ToList();

            // An older marker with no folders may come from a setup whose install folder was too deep to see.
            return (versioned || folders.Count > 0) && folders.All(l => Directory.Exists(Path.Combine(checkoutPath, l)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string FailureMessage(string setupCommand) =>
        $"Setup failed: the setup command \"{setupCommand}\" did not succeed, so build and test were not run. Fix the setup command (commands.setup) or the output above.";
}
