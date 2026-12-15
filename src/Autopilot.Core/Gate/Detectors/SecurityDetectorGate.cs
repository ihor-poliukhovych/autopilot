using Autopilot.Core.Diff;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate.Detectors;

/// <summary>
/// The gate check "security-detectors" (ADR 0152): runs the built-in detectors on the lines the change adds and turns
/// what they find into gate findings and warnings. A possible secret outside the test paths rejects the change and needs
/// a person (high risk); a possible secret in a test file, a new or floating package reference and a controller changed
/// without a test about access are warnings, shown in the gate log and the report.
/// </summary>
public static class SecurityDetectorGate
{
    /// <summary>The name of the check in the gate step's <c>checks</c> parameter.</summary>
    public const string Check = "security-detectors";

    /// <summary>The prefix of the rule ids this check adds: <c>security.secret</c> and so on.</summary>
    public const string RulePrefix = "security.";

    /// <summary>True when the comma-separated <c>checks</c> parameter names this check.</summary>
    public static bool IsOn(IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters.TryGetValue("checks", out var checks)
            && checks.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Contains(Check, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The files of a unified diff with their added lines and the line number of each in the new file. A deleted file adds none
    /// and is left out.
    /// </summary>
    public static DetectorInput InputOf(string diff) =>
        new([.. UnifiedDiffParser.Parse(diff ?? string.Empty)
            .Select(f =>
            {
                var added = f.Hunks.SelectMany(h => h.Lines).Where(l => l.Kind == "add").ToList();
                return new ChangedFile(f.Path, [.. added.Select(l => l.Text)])
                {
                    LineNumbers = added.All(l => l.NewNumber is not null) ? [.. added.Select(l => l.NewNumber!.Value)] : null,
                };
            })
            .Where(f => f.AddedLines.Count > 0)]);

    /// <summary>
    /// The decision with the detectors' findings added. A finding that rejects turns a passed decision into a rejected one;
    /// warnings never do.
    /// </summary>
    public static GateDecision Apply(GateDecision decision, string diff, IReadOnlyList<string> testPaths)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var found = BuiltInDetectors.Run(InputOf(diff), testPaths: testPaths);
        if (found.Count == 0)
        {
            return decision;
        }

        var findings = new List<GateFinding>(decision.Findings);
        var warnings = new List<GateFinding>(decision.Warnings);
        foreach (var hit in found)
        {
            var rule = RulePrefix + hit.DetectorId;
            var message = hit.Line is { } line ? $"{hit.FilePath}:{line}: {hit.Message}" : $"{hit.FilePath}: {hit.Message}";
            if (hit.DetectorId == SecretDetector.DetectorId && !GlobMatcher.IsMatch(hit.FilePath, testPaths ?? []))
            {
                findings.Add(new GateFinding(rule, message + " Remove it and read the value from the environment; a person must check.", HighRisk: true));
            }
            else
            {
                warnings.Add(new GateFinding(rule, message));
            }
        }

        return decision with
        {
            Outcome = findings.Count == 0 ? decision.Outcome : GateOutcome.Rejected,
            Findings = findings,
            Warnings = warnings,
        };
    }
}
