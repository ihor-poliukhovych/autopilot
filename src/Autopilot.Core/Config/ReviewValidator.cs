namespace Autopilot.Core.Config;

/// <summary>Checks of the <c>secondOpinion</c> reviewer and the <c>investigate</c> read-only run.</summary>
internal static class ReviewValidator
{
    public static void SecondOpinion(AutopilotConfig config, List<string> problems)
    {
        var second = config.SecondOpinion;
        if (second is null)
        {
            problems.Add("secondOpinion is missing. Remove the \"secondOpinion\" key to use the defaults.");
            return;
        }

        if (!second.Enabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(second.Model))
        {
            problems.Add("secondOpinion.model is empty. Name the model of the second opinion, or set secondOpinion.enabled to false.");
            return;
        }

        ModelValidator.ModelSettings("secondOpinion.", second.Model, null, problems);
        var same = new[] { config.Roles?.Reviewer?.Model, config.Model }
            .Any(m => !string.IsNullOrWhiteSpace(m) && string.Equals(m.Trim(), second.Model.Trim(), StringComparison.OrdinalIgnoreCase));
        if (same)
        {
            problems.Add($"secondOpinion.model is \"{second.Model}\", the same as the reviewer's model. A second opinion must use a different model.");
        }
    }

    public static void Investigate(AutopilotConfig config, List<string> problems)
    {
        var investigate = config.Investigate;
        if (investigate is null)
        {
            problems.Add("investigate is missing. Remove the \"investigate\" key to use the defaults.");
            return;
        }

        ModelValidator.AddIfNotPositive(problems, "investigate.timeoutMinutes", investigate.TimeoutMinutes);
        ModelValidator.AddIfNotPositive(problems, "investigate.maxToolCalls", investigate.MaxToolCalls);
        if (investigate.MaxCostUsd is <= 0)
        {
            problems.Add("investigate.maxCostUsd must be above 0. Remove it for no cap.");
        }

        foreach (var (server, tools) in investigate.Mcp ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            if (string.IsNullOrWhiteSpace(server) || server.Contains("__", StringComparison.Ordinal))
            {
                problems.Add($"investigate.mcp has the server name \"{server}\". Use a name of the project's .mcp.json without \"__\".");
            }

            if (tools is null || tools.Count == 0)
            {
                problems.Add($"investigate.mcp.{server} lists no tool. Name each tool the investigation may call, or remove the server.");
            }
            else if (tools.Any(t => string.IsNullOrWhiteSpace(t) || t.Contains('*', StringComparison.Ordinal) || t.Contains("__", StringComparison.Ordinal)))
            {
                problems.Add($"investigate.mcp.{server} has a tool that is empty, has a wildcard or has \"__\". Name each tool exactly, as the server calls it.");
            }
        }
    }
}
