using Autopilot.Core;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Commands;

public static partial class DoctorCommand
{
    /// <summary>
    /// The doctor line for the runners the project uses (ADR 0195): null when every role runs on the subscription. An api
    /// runner whose key variable is not set is a failure, and runs do not start on that runner. The line names the
    /// variable, never its value.
    /// </summary>
    public static CheckResult? RunnerCheck(AutopilotConfig? config, Func<string, string?>? getEnvironmentVariable = null)
    {
        if (config is null)
        {
            return null;
        }

        var get = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var roles = Enum.GetValues<AgentRole>()
            .Select(role => (role, runner: RunnerKinds.Resolve(config, config.Roles?.For(role))))
            .Where(x => x.runner != RunnerKinds.Subscription)
            .ToList();
        if (roles.Count == 0)
        {
            return null;
        }

        var kinds = string.Join(", ", roles.Select(x => x.runner).Distinct(StringComparer.Ordinal));
        var variable = RunnerKinds.KeyVariable(config);
        if (roles.Any(x => x.runner == RunnerKinds.Api) && RunnerKinds.MissingKeyProblem(RunnerKinds.Api, variable, get) is { } problem)
        {
            return new CheckResult(CheckStatus.Fail, "runner", problem,
                $"Set {variable} in the environment of the process that runs Autopilot, or set runner to \"subscription\". Runs on the api runner do not start until it is set.");
        }

        return new CheckResult(CheckStatus.Ok, "runner",
            $"{kinds} for {roles.Count} role(s)" + (roles.Any(x => x.runner == RunnerKinds.Api) ? $"; the key is read from {variable}" : string.Empty));
    }
}
