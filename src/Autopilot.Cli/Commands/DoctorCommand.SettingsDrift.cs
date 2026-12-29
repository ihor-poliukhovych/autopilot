using Autopilot.Core.Config;

namespace Autopilot.Cli.Commands;

public static partial class DoctorCommand
{
    /// <summary>
    /// WARN when the repository has its own <c>.autopilot/autopilot.json</c> and the workspace copy differs from it (issue 634).
    /// The workspace copy is the one in use; <c>project import-local</c> refreshes it. Null when either file is missing or they match.
    /// </summary>
    public static CheckResult? SettingsDriftCheck(string repositoryFolder, string dataFolder)
    {
        var repoFile = ConfigLoader.ConfigPath(repositoryFolder);
        var workspaceFile = ConfigLoader.ConfigPath(repositoryFolder, dataFolder);
        if (!File.Exists(repoFile) || !File.Exists(workspaceFile) || string.Equals(Path.GetFullPath(repoFile), Path.GetFullPath(workspaceFile), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            // pool.startCommand is the workspace's own: it is never copied from the repository (ADR 0293).
            static string Comparable(string file)
            {
                var config = ConfigLoader.LoadFile(file);
                return ConfigLoader.Serialize(config.Pool is null ? config : config with { Pool = config.Pool with { StartCommand = null } });
            }

            if (Comparable(repoFile) == Comparable(workspaceFile))
            {
                return null;
            }
        }
        catch (ConfigException)
        {
            return null; // an unreadable file is reported by the config check
        }

        return new CheckResult(CheckStatus.Warn, "settings copy", $"the repository's {repoFile} differs from the workspace copy {workspaceFile}; runs use the workspace copy",
            "Run 'autopilot project import-local <repo> --key <key>' to copy the repository file over the workspace copy, or edit the workspace copy.");
    }
}
