using System.Globalization;
using System.Text;

namespace Autopilot.Core.Onboarding.Prompts;

/// <summary>The onboarding analyst prompt: fixed template text plus the detected facts and the repository sample.</summary>
public static class AnalystPrompt
{
    public const string Header = """
        You are the onboarding analyst of Autopilot. You read a repository and propose knowledge base entries
        that help coding agents work in it. You only read; you never change files.

        Propose one entry for each kind below that the repository gives you evidence for. Skip a kind when the
        repository shows nothing for it; never invent commands, paths or conventions.
        """;

    public const string OutputRules = """
        Answer with one JSON object and nothing else, in this shape:

        {"proposals": [{"kind": "<kind id>", "title": "<short title>", "body": "<markdown text of the entry>",
          "files": ["<repository path you read>"], "facts": ["<fact name or short fact you rely on>"],
          "reason": "<one sentence why this helps>", "conflicts": ["<rule file>: <the statement of this entry that conflicts with it>"]}]}

        Rules:
        - "kind" must be one of the kind ids listed above.
        - Every proposal must cite at least one file in "files" and at least one fact in "facts".
          A proposal without citations is rejected.
        - "body" is plain markdown without front matter; it states what the code shows, with concrete paths and commands.
        - "conflicts" is optional. Compare every statement of the Code style entry with the repository rule files given below
          (CLAUDE.md, AGENTS.md, CONTRIBUTING.md, .claude/rules). For each statement that contradicts one of them, add one string
          naming the file and the statement. Leave it out or empty when there is no contradiction. Never copy a rule file into "body".
        """;

    public static string Build(OnboardingFacts facts, RepositorySample sample, IReadOnlyList<RuleFile>? ruleFiles = null)
    {
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(sample);
        var sb = new StringBuilder();
        sb.Append(Header).Append("\n\n## Kinds\n\n");
        foreach (var kind in OnboardingProposalKinds.All)
        {
            sb.Append("- `").Append(kind.Id).Append("` (").Append(kind.Title).Append("): ").Append(kind.Ask);
            if (kind.Always)
            {
                sb.Append(" Always included for the ").Append(string.Join(" and ", kind.Roles ?? [])).Append(" roles.");
            }

            sb.Append('\n');
        }

        sb.Append("\n## Detected facts\n\n");
        var any = false;
        foreach (var f in facts.StyleFacts.Where(f => !f.IsUnknown))
        {
            any = true;
            sb.Append("- ").Append(f.Name).Append(": ").Append(f.Value)
                .Append(" (share ").Append(f.Share.ToString("0.##", CultureInfo.InvariantCulture)).Append(')');
            if (f.ExamplePaths.Count > 0) sb.Append("; e.g. ").Append(string.Join(", ", f.ExamplePaths));
            sb.Append('\n');
        }

        foreach (var (name, c) in facts.Conventions.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            any = true;
            sb.Append("- ").Append(name).Append(": ").Append(c.Value)
                .Append(" (confidence ").Append(c.Confidence.ToString("0.##", CultureInfo.InvariantCulture)).Append(")\n");
        }

        foreach (var a in facts.Assets)
        {
            any = true;
            sb.Append("- agent asset: ").Append(a.RelativePath).Append(" (").Append(a.Group).Append(")\n");
        }

        if (!any) sb.Append("(none detected)\n");

        sb.Append("\n## Repository sample\n\n");
        if (sample.LeftOut > 0)
        {
            sb.Append(sample.LeftOut).Append(" more files were left out by the sample limits; use your read tools if you need them.\n\n");
        }

        foreach (var file in sample.Files)
        {
            sb.Append("### ").Append(file.RelativePath).Append(file.Truncated ? " (cut)" : "").Append("\n\n```\n")
                .Append(file.Content.Replace("```", "``​`")).Append("\n```\n\n");
        }

        if (ruleFiles is { Count: > 0 })
        {
            sb.Append("## Repository rule files\n\n");
            foreach (var rule in ruleFiles)
            {
                sb.Append("### ").Append(rule.RelativePath).Append(rule.Truncated ? " (cut)" : "").Append("\n\n```\n")
                    .Append(rule.Content.Replace("```", "``​`")).Append("\n```\n\n");
            }
        }

        sb.Append("## Output\n\n").Append(OutputRules).Append('\n');
        return sb.ToString();
    }
}
