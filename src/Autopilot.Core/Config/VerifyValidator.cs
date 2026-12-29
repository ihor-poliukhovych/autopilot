namespace Autopilot.Core.Config;

/// <summary>Checks of the <c>verify</c> setting: environments, deployed-commit commands and check commands.</summary>
internal static class VerifyValidator
{
    public static void Check(AutopilotConfig config, List<string> problems)
    {
        if (config.Verify is null)
        {
            problems.Add("verify is missing. Remove the \"verify\" key to verify no environment.");
        }
        else if (config.Verify.Environments is null)
        {
            problems.Add("verify.environments must be a list. Use [\"dev\"], [\"dev\", \"prod\"] or [] for none.");
        }
        else
        {
            Environments(config.Verify, problems);
        }

        CheckCommands(config.Verify, problems);
    }

    private static bool IsEnvironment(string? environment) =>
        string.Equals(environment?.Trim(), VerifyConfig.Dev, StringComparison.OrdinalIgnoreCase)
        || string.Equals(environment?.Trim(), VerifyConfig.Prod, StringComparison.OrdinalIgnoreCase);

    private static void Environments(VerifyConfig verify, List<string> problems)
    {
        foreach (var environment in verify.Environments.Where(e => !IsEnvironment(e)))
        {
            problems.Add($"verify.environments has \"{environment}\". Use \"dev\" or \"prod\".");
        }

        foreach (var (environment, command) in verify.DeployedCommitCommand ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            if (!IsEnvironment(environment))
            {
                problems.Add($"verify.deployedCommitCommand has the key \"{environment}\". Use \"dev\" or \"prod\".");
            }
            else if (command is null || command.Count == 0 || command.Any(string.IsNullOrWhiteSpace))
            {
                problems.Add($"verify.deployedCommitCommand.{environment} must be a list of arguments, for example [\"scripts/deployed-commit.sh\"].");
            }
        }
    }

    private static void CheckCommands(VerifyConfig? verify, List<string> problems)
    {
        foreach (var (environment, command) in verify?.CheckCommand ?? new Dictionary<string, VerifyCheckCommand>())
        {
            if (!IsEnvironment(environment))
            {
                problems.Add($"verify.checkCommand has \"{environment}\". Use \"dev\" or \"prod\".");
            }
            else if (command is null || command.Args is null || command.Args.Count == 0 || string.IsNullOrWhiteSpace(command.Args[0]))
            {
                problems.Add($"verify.checkCommand.{environment} needs \"args\": the executable and its arguments as a list.");
            }
            else if (command.TimeoutSeconds is <= 0 or > 24 * 3600)
            {
                problems.Add($"verify.checkCommand.{environment}.timeoutSeconds is {command.TimeoutSeconds}. It must be between 1 and {24 * 3600}.");
            }
        }
    }
}
