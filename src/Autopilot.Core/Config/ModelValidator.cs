namespace Autopilot.Core.Config;

/// <summary>Checks of model, effort, runner and API key variable settings, and the small helper the other validators share.</summary>
internal static class ModelValidator
{
    public static void ModelSettings(string prefix, string? model, string? effort, List<string> problems)
    {
        var known = Autopilot.Core.Models.KnownModels.Default;
        if (model is not null && !known.IsKnown(model))
        {
            problems.Add($"{prefix}model is \"{model}\". Use one of: {string.Join(", ", known.Ids)}, or remove it.");
        }

        if (effort is not null && !Autopilot.Core.Models.EffortLevels.IsValid(effort))
        {
            problems.Add($"{prefix}effort is \"{effort}\". Use one of: {string.Join(", ", Autopilot.Core.Models.EffortLevels.All)}, or remove it.");
        }
    }

    public static void Runner(AutopilotConfig config, List<string> problems)
    {
        if (!RunnerKinds.IsValid(config.Runner))
        {
            problems.Add($"runner is \"{config.Runner}\". Use one of: {string.Join(", ", RunnerKinds.All)}, or remove it.");
        }

        if (config.ApiKeyVariable is not null && !RunnerKinds.IsValidVariableName(config.ApiKeyVariable.Trim()))
        {
            problems.Add("apiKeyVariable must be the name of an environment variable (letters, digits and underscores), never the key itself. Remove it to use ANTHROPIC_API_KEY.");
        }
    }

    public static void AddIfNotPositive(List<string> problems, string name, int value)
    {
        if (value <= 0)
        {
            problems.Add($"{name} is {value}. It must be greater than 0.");
        }
    }
}
