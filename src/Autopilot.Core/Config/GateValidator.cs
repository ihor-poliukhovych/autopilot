namespace Autopilot.Core.Config;

/// <summary>Checks of the <c>gate</c> setting.</summary>
internal static class GateValidator
{
    public static void Check(AutopilotConfig config, List<string> problems)
    {
        if (config.Gate is null)
        {
            problems.Add("gate is missing. Remove the \"gate\" key to use the defaults, or fill in its limits.");
            return;
        }

        Limits(config.Gate, problems);

        if ((config.Gate.DocPaths ?? []).Any(string.IsNullOrWhiteSpace))
        {
            problems.Add("gate.docPaths has an empty entry. Remove it, or list glob patterns such as \"docs/**\".");
        }

        if ((config.Gate.GeneratedPaths ?? []).Any(string.IsNullOrWhiteSpace))
        {
            problems.Add("gate.generatedPaths has an empty entry. Remove it, or list glob patterns such as \"**/Migrations/*.Designer.cs\".");
        }

        if ((config.Gate.AlwaysRunTests ?? []).Any(e => e is null || string.IsNullOrWhiteSpace(e.Project)))
        {
            problems.Add("gate.alwaysRunTests has an entry without a project. Give each entry a test project path, for example \"tests/Foo.Tests/Foo.Tests.csproj\".");
        }

        Commands(config.Gate, problems);
    }

    private static void Limits(GateConfig gate, List<string> problems)
    {
        ModelValidator.AddIfNotPositive(problems, "gate.maxFilesChanged", gate.MaxFilesChanged);
        ModelValidator.AddIfNotPositive(problems, "gate.maxSourceLinesChanged", gate.MaxSourceLinesChanged);
        ModelValidator.AddIfNotPositive(problems, "gate.maxSliceMultiplier", gate.MaxSliceMultiplier);
        foreach (var (name, preset) in gate.Presets ?? new Dictionary<string, GatePreset>())
        {
            if (preset is null)
            {
                problems.Add($"gate.presets.{name} is empty. Give it maxFilesChanged and maxSourceLinesChanged.");
                continue;
            }

            ModelValidator.AddIfNotPositive(problems, $"gate.presets.{name}.maxFilesChanged", preset.MaxFilesChanged);
            ModelValidator.AddIfNotPositive(problems, $"gate.presets.{name}.maxSourceLinesChanged", preset.MaxSourceLinesChanged);
        }

        if (!string.IsNullOrWhiteSpace(gate.Preset) && GatePreset.Find(gate, gate.Preset) is null)
        {
            var names = string.Join(", ", (gate.Presets ?? new Dictionary<string, GatePreset>()).Keys);
            problems.Add($"gate.preset is \"{gate.Preset}\". Use one of: {names}, or remove it.");
        }
    }

    private static void Commands(GateConfig gate, List<string> problems)
    {
        if (gate.CommandTimeoutMinutes is { } gateMinutes &&gateMinutes is <= 0 or > 24 * 60)
        {
            problems.Add($"gate.commandTimeoutMinutes is {gateMinutes}. It must be between 1 and {24 * 60} (minutes). Remove it to use the default of {GateConfig.DefaultCommandTimeoutMinutes}.");
        }

        if (gate.MaxConcurrentTestSteps < 1)
        {
            problems.Add($"gate.maxConcurrentTestSteps is {gate.MaxConcurrentTestSteps}. It must be 1 or more. Remove it to use the default of 1.");
        }

        if (!GateScopes.All.Contains(gate.Scope ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"gate.scope is \"{gate.Scope}\". Use one of: {string.Join(", ", GateScopes.All)}.");
        }

        if (gate.TestReport is null)
        {
            problems.Add("gate.testReport is missing. Remove the key to auto-detect the report format.");
        }
        else if (!TestReportKinds.All.Contains(gate.TestReport.Kind ?? string.Empty, StringComparer.Ordinal))
        {
            problems.Add($"gate.testReport.kind is \"{gate.TestReport.Kind}\". Use one of: {string.Join(", ", TestReportKinds.All)}.");
        }
    }
}
