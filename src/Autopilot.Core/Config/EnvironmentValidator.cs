using Autopilot.Core.Process;

namespace Autopilot.Core.Config;

/// <summary>Checks of the sandbox account, the environment variables passed to children and the module types.</summary>
internal static class EnvironmentValidator
{
    public static void Sandbox(AutopilotConfig config, List<string> problems)
    {
        if (config.Sandbox?.RunAs is { } runAs && string.IsNullOrWhiteSpace(runAs))
        {
            problems.Add("sandbox.runAs is empty. Name a Windows account such as \"agent\", or remove the key to run as the current user.");
        }
    }

    public static void PassEnvironment(AutopilotConfig config, List<string> problems)
    {
        foreach (var name in config.PassEnvironment ?? [])
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                problems.Add("passEnvironment has an empty entry. Remove it.");
            }
            else if (ChildEnvironment.IsNeverPassed(name))
            {
                problems.Add($"passEnvironment entry \"{name}\" is not allowed: ANTHROPIC_* and AUTOPILOT_* variables are never passed to the agent or to build and test commands. Remove it.");
            }
            else if (config.ApiKeyVariable is { } keyVariable && string.Equals(name.Trim(), keyVariable.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"passEnvironment entry \"{name}\" is the apiKeyVariable: the key reaches only the claude process of an api runner, never build and test commands. Remove it.");
            }
        }
    }

    public static void Modules(AutopilotConfig config, List<string> problems)
    {
        if (config.Modules is null)
        {
            problems.Add("modules is missing. Remove the \"modules\" key to use local files.");
            return;
        }

        Module(problems, "modules.workItems", config.Modules.WorkItems, ConfigLoader.KnownWorkItemTypes);
        Module(problems, "modules.publisher", config.Modules.Publisher, ConfigLoader.KnownPublisherTypes);
        Module(problems, "modules.diagnostics", config.Modules.Diagnostics, ConfigLoader.KnownDiagnosticsTypes);
    }

    private static void Module(List<string> problems, string name, ModuleConfig? module, IReadOnlyList<string> known)
    {
        if (module is null || string.IsNullOrWhiteSpace(module.Type))
        {
            problems.Add($"{name}.type is missing. Use one of: {string.Join(", ", known)}.");
            return;
        }

        if (!known.Contains(module.Type, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"{name}.type \"{module.Type}\" is unknown. Use one of: {string.Join(", ", known)}.");
            return;
        }

        if (ConfigLoader.NotAvailableYet.Contains(module.Type, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"{name}.type \"{module.Type}\" is not available yet. Use \"{known[0]}\" for now.");
        }
    }
}
