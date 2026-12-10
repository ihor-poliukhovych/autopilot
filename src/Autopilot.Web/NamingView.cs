using System.Text.RegularExpressions;
using Autopilot.Core;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Web;

/// <summary>The sample task every example is built from.</summary>
public sealed record NamingSample(string Id, string Title, IReadOnlyList<string> Labels);

/// <summary>
/// One template of the Naming section. <paramref name="Marker"/> is "detected" (the value is what the history
/// proposed), "default" (empty: the tool default applies) or "edited" (a person's own value).
/// </summary>
public sealed record NamingPart(
    string Setting,
    string Label,
    string? Value,
    string DefaultValue,
    string? DetectedValue,
    string Marker,
    string Evidence,
    IReadOnlyList<string> EvidenceExamples,
    string Example,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Warnings);

/// <summary>The Naming section of the review step.</summary>
public sealed record NamingView(bool HasHistory, string? Note, NamingSample Sample, IReadOnlyList<NamingPart> Parts, bool Valid);

/// <summary>The live example and the problems of one template, without the detection evidence.</summary>
public sealed record NamingPreviewPart(string Setting, string Example, IReadOnlyList<string> Problems);

public sealed record NamingPreview(NamingSample Sample, IReadOnlyList<NamingPreviewPart> Parts, bool Valid);

/// <summary>One template in the naming check: the template in effect, the sample result, the problems and the warnings.</summary>
public sealed record NamingCheckPart(string Setting, string Template, string Example, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings);

public sealed record NamingCheck(NamingSample Sample, bool HasHistory, IReadOnlyList<NamingCheckPart> Parts, bool Passed);

public sealed record NamingBody(string? BranchTemplate, string? CommitTemplate, string? PrTitleTemplate);

/// <summary>Builds the Naming section from the detected conventions and the templates in the draft. Pure.</summary>
public static partial class NamingViews
{
    public static readonly NamingSample Sample = new("42", "Add retry to the upload client", ["bug"]);

    private static readonly WorkItem SampleItem = new(Sample.Id, Sample.Title, string.Empty, [.. Sample.Labels]);

    [GeneratedRegex(@"^[A-Za-z]+(\([^)]+\))?!?:\s*(\[[^\]]+\])")]
    private static partial Regex AreaTag();

    [GeneratedRegex(@"^[A-Za-z]+\(([^)]+)\)!?:")]
    private static partial Regex Scope();

    public static NamingView Build(ConventionProposal? c, string? branch, string? commit, string? prTitle)
    {
        var hasHistory = c is { HasHistory: true };
        var detected = ProjectProposal.WithConventions(new AutopilotConfig(), c);
        var preview = Preview(branch, commit, prTitle);
        var note = hasHistory ? null : c?.Note ?? "There is no git history to read naming conventions from, so the defaults are offered.";
        var defaults = new AutopilotConfig();

        var parts = new List<NamingPart>
        {
            Part("branchTemplate", "Branch name (applied only when {id} is its only placeholder)", branch, defaults.BranchPrefix + "{id}", detected.BranchTemplate,
                hasHistory ? c!.BranchPattern : null, "branch names", preview.Parts[0]),
            Part("commitTemplate", "Commit message", commit, "(plain subject: the commit style)", detected.CommitTemplate,
                hasHistory ? c!.CommitPattern : null, "commit subjects", preview.Parts[1]),
            Part("prTitleTemplate", "Pull request title", prTitle, NamingTemplates.DefaultPrTitle, detected.PrTitleTemplate,
                hasHistory ? c!.PullRequestTitlePattern : null, "pull request titles", preview.Parts[2]),
        };
        return new NamingView(hasHistory, note, Sample, parts, preview.Valid);
    }

    private static NamingPart Part(string setting, string label, string? value, string defaultValue, string? detected,
        ConventionFinding? finding, string noun, NamingPreviewPart preview)
    {
        var has = !string.IsNullOrWhiteSpace(value);
        var marker = !has ? "default" : detected is not null && string.Equals(value!.Trim(), detected, StringComparison.Ordinal) ? "detected" : "edited";
        var counted = finding is { Confidence: > 0, Matched: { } m, Total: { } t } ? $"{m} of {t} {noun} match" : null;
        string evidence;
        if (finding is null)
        {
            evidence = "No history to read: the default is shown as a default, not as a verified convention.";
        }
        else if (detected is not null)
        {
            evidence = counted is null ? $"Detected from the history: {finding.Value}." : $"{counted} {finding.Value}.";
        }
        else if (finding.Confidence > 0 && counted is not null)
        {
            evidence = $"No usable pattern: {counted} \"{finding.Value}\", which needs no template. The default is used.";
        }
        else
        {
            evidence = $"No pattern found in the {noun}. The default is used.";
        }

        var warnings = finding is { Confidence: > 0 } ? Unfillable(finding) : [];
        if (setting == "branchTemplate" && finding is { Confidence: > 0 } && detected is null)
        {
            warnings = [.. warnings, $"The branch names look like \"{finding.Value}\", but a template needs {{id}}, so none was proposed."];
        }

        return new NamingPart(setting, label, has ? value!.Trim() : null, defaultValue, detected, marker, evidence,
            finding is { Confidence: > 0 } ? finding.Examples : [], preview.Example, preview.Problems, warnings);
    }

    /// <summary>Parts of the detected examples that no placeholder can fill: an area tag or a scope.</summary>
    private static IReadOnlyList<string> Unfillable(ConventionFinding finding)
    {
        var warnings = new List<string>();
        var area = finding.Examples.FirstOrDefault(e => AreaTag().IsMatch(e));
        if (area is not null)
        {
            var tag = AreaTag().Match(area).Groups[2].Value;
            warnings.Add($"The history uses an area tag such as {tag} (\"{area}\"). No placeholder can fill it, so the proposed template leaves it out. Write it as fixed text if it never changes, or accept that it is missing.");
        }

        var scope = finding.Examples.FirstOrDefault(e => Scope().IsMatch(e));
        if (scope is not null)
        {
            warnings.Add($"The history uses a scope such as ({Scope().Match(scope).Groups[1].Value}) (\"{scope}\"). No placeholder can fill it, so the proposed template leaves it out.");
        }

        return warnings;
    }

    /// <summary>
    /// The naming check of the Settings page: the template in effect, the sample result, the problems (blocking) and the
    /// warnings (history mismatch, never blocking) of each template. No history gives no warning.
    /// </summary>
    public static NamingCheck Check(AutopilotConfig config, ConventionProposal? c)
    {
        ArgumentNullException.ThrowIfNull(config);
        var all = Problems(config);
        List<string> Of(string setting) => [.. all.Where(p => p.StartsWith(setting, StringComparison.Ordinal))];
        var hasHistory = c is { HasHistory: true };
        var commit = NamingTemplates.Commit(config, SampleItem, 1).Split('\n')[0];
        var pr = NamingTemplates.PullRequestTitle(config, SampleItem);
        var parts = new List<NamingCheckPart>
        {
            new("branchTemplate", NamingTemplates.EffectiveBranchTemplate(config), NamingTemplates.Branch(config, SampleItem), Of("branchTemplate"), []),
            new("commitTemplate", string.IsNullOrWhiteSpace(config.CommitTemplate) ? "(plain subject: the commit style)" : config.CommitTemplate,
                commit, Of("commitTemplate"), hasHistory ? HistoryWarning("commit message", commit, c!.CommitPattern, "commit subjects") : []),
            new("prTitleTemplate", NamingTemplates.EffectivePrTitleTemplate(config), pr, Of("prTitleTemplate"),
                hasHistory ? HistoryWarning("pull request title", pr, c!.PullRequestTitlePattern, "pull request titles") : []),
        };
        return new NamingCheck(Sample, hasHistory, parts, parts.All(p => p.Problems.Count == 0));
    }

    private static IReadOnlyList<string> HistoryWarning(string what, string example, ConventionFinding finding, string noun)
    {
        if (finding.Confidence <= 0)
        {
            return [];
        }

        var shape = ConventionDetector.ShapeOf(example);
        if (shape == finding.Value)
        {
            return [];
        }

        var sample = finding.Examples.Count > 0 ? $" (for example \"{finding.Examples[0]}\")" : string.Empty;
        return [$"The {noun} in the history follow \"{finding.Value}\"{sample}, but this template gives \"{example}\", which looks like \"{shape}\". The {what} will not match the repository's habit."];
    }

    /// <summary>The examples and the problems of the three templates, built from the sample task. Empty or null means the default.</summary>
    public static NamingPreview Preview(string? branch, string? commit, string? prTitle)
    {
        string? Clean(string? t) => string.IsNullOrWhiteSpace(t) ? null : t.Trim();
        var config = new AutopilotConfig { BranchTemplate = Clean(branch), CommitTemplate = Clean(commit), PrTitleTemplate = Clean(prTitle) };
        var all = Problems(config);
        List<string> Of(string setting) => [.. all.Where(p => p.StartsWith(setting, StringComparison.Ordinal))];
        var branchProblems = Of("branchTemplate");
        var commitProblems = Of("commitTemplate");
        var prProblems = Of("prTitleTemplate");
        var parts = new List<NamingPreviewPart>
        {
            new("branchTemplate", NamingTemplates.Branch(config, SampleItem), branchProblems),
            new("commitTemplate", NamingTemplates.Commit(config, SampleItem, 1).Split('\n')[0], commitProblems),
            new("prTitleTemplate", NamingTemplates.PullRequestTitle(config, SampleItem), prProblems),
        };
        return new NamingPreview(Sample, parts, parts.All(p => p.Problems.Count == 0));
    }

    /// <summary>
    /// Every problem of the three templates: unknown placeholders, unbalanced braces, a branch template without {id}
    /// (all from <see cref="NamingTemplates.Validate"/>) and a branch name git would refuse.
    /// </summary>
    public static IReadOnlyList<string> Problems(AutopilotConfig config)
    {
        var problems = new List<string>();
        problems.AddRange(NamingTemplates.Validate("branchTemplate", config.BranchTemplate, requireId: true));
        problems.AddRange(NamingTemplates.Validate("commitTemplate", config.CommitTemplate, requireId: false));
        problems.AddRange(NamingTemplates.Validate("prTitleTemplate", config.PrTitleTemplate, requireId: false));
        if (!problems.Any(p => p.StartsWith("branchTemplate", StringComparison.Ordinal)))
        {
            var branch = NamingTemplates.Branch(config, SampleItem);
            if (IllegalBranchReason(branch) is { } reason)
            {
                problems.Add($"branchTemplate \"{NamingTemplates.EffectiveBranchTemplate(config)}\" gives the branch name \"{branch}\", which git refuses: {reason}.");
            }
        }

        return problems;
    }

    /// <summary>Why git would refuse a branch name (see git check-ref-format), or null when it is fine.</summary>
    public static string? IllegalBranchReason(string name)
    {
        if (name.Length == 0) { return "it is empty"; }
        if (name.Any(char.IsWhiteSpace)) { return "it contains a space"; }
        if (name.Any(char.IsControl)) { return "it contains a control character"; }
        foreach (var bad in new[] { "~", "^", ":", "?", "*", "[", "\\" })
        {
            if (name.Contains(bad, StringComparison.Ordinal)) { return $"it contains \"{bad}\""; }
        }

        if (name.Contains("..", StringComparison.Ordinal)) { return "it contains \"..\""; }
        if (name.Contains("@{", StringComparison.Ordinal)) { return "it contains \"@{\""; }
        if (name.Contains("//", StringComparison.Ordinal)) { return "it contains \"//\""; }
        if (name.StartsWith('/') || name.EndsWith('/')) { return "it starts or ends with \"/\""; }
        if (name.StartsWith('-')) { return "it starts with \"-\""; }
        if (name.EndsWith('.') || name.EndsWith(".lock", StringComparison.Ordinal)) { return "it ends with \".\" or \".lock\""; }
        if (name == "@") { return "it is \"@\""; }
        if (name.Split('/').Any(part => part.StartsWith('.'))) { return "a part starts with \".\""; }
        return null;
    }
}
