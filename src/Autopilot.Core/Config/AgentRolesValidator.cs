using System.Text.Json;

namespace Autopilot.Core.Config;

/// <summary>Checks of the per-role agent settings and the <c>spec</c> setting.</summary>
internal static class AgentRolesValidator
{
    public static void Roles(AutopilotConfig config, List<string> problems)
    {
        if (config.Roles is null)
        {
            problems.Add("roles is missing. Remove the \"roles\" key to use the defaults.");
            return;
        }

        foreach (var role in Enum.GetValues<AgentRole>())
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(role.ToString());
            var roleConfig = config.Roles.For(role);
            if (roleConfig is null)
            {
                problems.Add($"roles.{name} is missing. Remove it to use the default, or fill it in.");
                continue;
            }

            ModelValidator.AddIfNotPositive(problems, $"roles.{name}.maxToolCalls", roleConfig.MaxToolCalls);
            ModelValidator.AddIfNotPositive(problems, $"roles.{name}.stallCalls", roleConfig.StallCalls);
            if (roleConfig.TimeoutMinutes is { } minutes && minutes is <= 0 or > 24 * 60)
            {
                problems.Add($"roles.{name}.timeoutMinutes is {minutes}. It must be between 1 and {24 * 60} (minutes). Remove it to use the default of {RoleConfig.DefaultTimeoutMinutes(role)}.");
            }

            if (roleConfig.Runner is not null && !RunnerKinds.IsValid(roleConfig.Runner))
            {
                problems.Add($"roles.{name}.runner is \"{roleConfig.Runner}\". Use one of: {string.Join(", ", RunnerKinds.All)}, or remove it.");
            }

            if (roleConfig.AllowedTools is null || roleConfig.AllowedTools.Count == 0)
            {
                problems.Add($"roles.{name}.allowedTools is empty. The {name} agent needs at least Read, Grep and Glob.");
            }
        }
    }

    public static void Spec(AutopilotConfig config, List<string> problems)
    {
        if (config.Spec is null)
        {
            problems.Add("spec is missing. Remove the \"spec\" key to use the defaults.");
        }
        else if (config.Spec.UiPaths is null || config.Spec.UiWords is null)
        {
            problems.Add("spec.uiPaths and spec.uiWords must be lists. Remove them to use the defaults, or use [] for none.");
        }
    }
}
