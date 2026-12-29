using System.Text.RegularExpressions;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Redaction;

namespace Autopilot.Core.Onboarding;

/// <summary>What the auto setup did with one checklist item.</summary>
public static class AutoSetupOutcomes
{
    /// <summary>A setting was changed.</summary>
    public const string Applied = "applied";

    /// <summary>Nothing changed, on purpose: the current value is the right one, and the reason says why.</summary>
    public const string Kept = "kept";

    /// <summary>Not decided: a person must look. The reason says what to look at.</summary>
    public const string NeedsPerson = "needs-person";
}

/// <summary>One decision of the auto setup: the checklist item, the outcome, what is now set and why.</summary>
public sealed record AutoSetupDecision(string Item, string Outcome, string Summary, string Reason, AutoSetupUndo? Undo = null);

/// <summary>
/// What an undo of an auto-accepted knowledge entry needs: the entry's path in the workspace store, the SHA-256 of the text
/// that was written (the file is deleted only while it still has it) and the accepted proposal, which the undo rejects.
/// </summary>
public sealed record AutoSetupUndo(string File, string Sha256, long ProposalId);

/// <summary>The values the auto setup may change, as they were before it ran, so an undo can put them back.</summary>
public sealed record AutoSetupPrevious(string? BranchTemplate, string? CommitTemplate, string? PrTitleTemplate, string RepoAssets, string? Identity = null)
{
    public static AutoSetupPrevious Of(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new(config.BranchTemplate, config.CommitTemplate, config.PrTitleTemplate, config.RepoAssets ?? Config.RepoAssets.None, Pack(config.Identity));
    }

    public AutopilotConfig RestoreInto(AutopilotConfig config) =>
        config with { BranchTemplate = BranchTemplate, CommitTemplate = CommitTemplate, PrTitleTemplate = PrTitleTemplate, RepoAssets = RepoAssets, Identity = Unpack(Identity) };

    /// <summary>The identity as one comparable string ("name", a line break, "email"), or null when none is set.</summary>
    public static string? Pack(IdentityConfig? identity) => identity is null ? null : identity.Name + "\n" + identity.Email;

    public static IdentityConfig? Unpack(string? packed) =>
        packed is not null && packed.Split('\n', 2) is [var name, var email] ? new IdentityConfig { Name = name, Email = email } : null;
}

/// <summary>The config after the auto setup, every decision, and the values before.</summary>
public sealed record AutoSetupResult(AutopilotConfig Config, IReadOnlyList<AutoSetupDecision> Decisions, AutoSetupPrevious Previous)
{
    public bool Changed => Decisions.Any(d => d.Outcome == AutoSetupOutcomes.Applied);
}

/// <summary>
/// What the auto setup reads. <paramref name="History"/> is null when the folder has no git history;
/// <paramref name="ReadFile"/> returns a repository file's text by its path relative to the root, or null;
/// <paramref name="RepoAssetsChosen"/> is true when a person answered which repository files the agent sees (even "none").
/// </summary>
public sealed record AutoSetupInput(ConventionInput? History, IReadOnlyList<RepoAsset> Assets, Func<string, string?> ReadFile, bool RepoAssetsChosen = false, GitIdentity? GitAuthor = null);

/// <summary>
/// The auto setup of a new project (ADR 0105): the decisions a person used to make by hand on the project checklist,
/// made from the repository itself. Naming comes from the git history and the repository's own instructions; the
/// repository's rule files are turned on when none of them looks like it holds a secret; skills, commands, MCP config
/// and settings stay off. Pure: it reads only <see cref="AutoSetupInput"/> and writes nothing.
/// </summary>
public static class ProjectAutoSetup
{
    public const string ConventionsItem = "conventions";
    public const string RepoAssetsItem = "repo-assets";
    public const string StyleRuleItem = "style-rule";
    public const string IdentityItem = "identity";

    /// <summary>The confidence from which a pattern in the history is taken as the project's convention.</summary>
    public const double Sure = ProjectProposal.SureConfidence;

    /// <summary>The confidence from which a pattern below <see cref="Sure"/> is worth a question to a person; below it the default stays (ADR 0114).</summary>
    public const double Ask = 0.3;

    /// <summary>Rule files larger than this in total go into every prompt; a person decides about them.</summary>
    public const long MaxRulesBytes = 128 * 1024;

    /// <summary>The instruction files read for a stated commit convention.</summary>
    public static IReadOnlyList<string> InstructionFiles { get; } = ["CONTRIBUTING.md", "docs/CONTRIBUTING.md", ".github/CONTRIBUTING.md", "AGENTS.md", "CLAUDE.md"];

    /// <summary>Repository paths of a code style rule the repository already has.</summary>
    public static IReadOnlyList<string> StyleRulePaths { get; } = [".claude/rules/code-style.md", ".claude/rules/style.md", ".cursor/rules/code-style.md", ".github/instructions/code-style.instructions.md"];

    private static readonly Regex MergeSubject = new(@"^(Merged PR \d+:|Merge (pull request|branch|remote-tracking branch|tag)\b|Merge '|Merge "")", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AzureMerge = new(@"^Merged PR \d+:\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex SquashSuffix = new(@"^(.+?)\s+\(#\d+\)$", RegexOptions.Compiled);
    private static readonly Regex ConventionalMention = new(@"conventional\s*commits|conventionalcommits\.org", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // Marks that mean a real secret on their own. SecretRedactor.Secret (a key=value pair) is left out: it also fires on
    // prose such as "Secrets: never commit them", so it is judged by the value instead (see HoldsSecret).
    private static readonly string[] SecretMarks = [SecretRedactor.Token, SecretRedactor.PrivateKey, SecretRedactor.ConnectionString, SecretRedactor.Credentials];

    private static readonly Regex KeyValue = new(@"(?:password|passwd|pwd|passphrase|secret|token|api[_-]?key|apikey|access[_-]?key|private[_-]?key|account[_-]?key|credential)[\w.-]{0,40}[""']?[ \t]*[:=][ \t]*(?<val>""[^""\r\n]{0,4000}""?|'[^'\r\n]{0,4000}'?|[^\s,;&""'}\]]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    public static AutoSetupResult Decide(AutopilotConfig config, AutoSetupInput input)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(input);
        var previous = AutoSetupPrevious.Of(config);
        var decisions = new List<AutoSetupDecision>();

        (config, var naming) = Conventions(config, input);
        decisions.Add(naming);

        decisions.Add(Identity(ref config, input));

        var tracked = input.History is { Files.Count: > 0 } h ? h.Files.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var assets = tracked is null ? input.Assets : [.. input.Assets.Where(a => tracked.Contains(a.RelativePath))];
        if (assets.Count > 0)
        {
            (config, var repo) = RepoAssetsDecision(config, assets, input.ReadFile, input.RepoAssetsChosen);
            decisions.Add(repo);
        }

        if (StyleRule(config, assets) is { } style)
        {
            decisions.Add(style);
        }

        return new AutoSetupResult(config, decisions, previous);
    }

    /// <summary>
    /// Who the agent commits as (ADR 0155). With no identity set, the repository's git author is taken and shown, so a person
    /// confirms or changes it in Settings; without one the placeholder stays and a person is asked. A set identity is kept.
    /// </summary>
    private static AutoSetupDecision Identity(ref AutopilotConfig config, AutoSetupInput input)
    {
        if (config.Identity is { } set)
        {
            return new(IdentityItem, AutoSetupOutcomes.Kept, $"{set.Name} <{set.Email}>", "The agent identity was already set; it was left as it is.");
        }

        if (input.GitAuthor is { } git)
        {
            config = config with { Identity = new IdentityConfig { Name = git.Name, Email = git.Email } };
            return new(IdentityItem, AutoSetupOutcomes.Applied, $"{git.Name} <{git.Email}>",
                "Taken from the repository's git user.name and user.email: the agent's commits and pushed branches carry this author. Change it in Settings > Agent > Agent identity if it should be someone else.");
        }

        return new(IdentityItem, AutoSetupOutcomes.NeedsPerson, $"{GitIdentity.Default.Name} <{GitIdentity.Default.Email}>",
            "The repository has no git user.name and user.email, so the agent would commit as the placeholder. Set the author in Settings > Agent > Agent identity.");
    }

    /// <summary>
    /// The history without merge subjects, and pull request titles read from merge subjects when the tracker gave none
    /// ("Merged PR 12: title" of Azure DevOps, "title (#n)" of a GitHub squash merge).
    /// </summary>
    public static ConventionInput CleanHistory(ConventionInput history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var commits = history.CommitSubjects.Where(s => !MergeSubject.IsMatch(s.Trim())).ToList();
        var titles = history.PullRequestTitles;
        if (titles is null)
        {
            var found = new List<string>();
            foreach (var s in history.CommitSubjects.Select(s => s.Trim()))
            {
                if (AzureMerge.Match(s) is { Success: true } a) found.Add(a.Groups[1].Value.Trim());
                else if (SquashSuffix.Match(s) is { Success: true } q) found.Add(q.Groups[1].Value.Trim());
            }

            titles = found.Count > 0 ? found : null;
        }

        // A squash merge subject is also the commit itself: keep it as a commit, without the "(#n)" suffix.
        commits = [.. commits.Select(s => SquashSuffix.Match(s.Trim()) is { Success: true } q ? q.Groups[1].Value.Trim() : s)];
        return history with { CommitSubjects = commits, PullRequestTitles = titles };
    }

    private static (AutopilotConfig, AutoSetupDecision) Conventions(AutopilotConfig config, AutoSetupInput input)
    {
        if (!string.IsNullOrWhiteSpace(config.BranchTemplate) || !string.IsNullOrWhiteSpace(config.CommitTemplate) || !string.IsNullOrWhiteSpace(config.PrTitleTemplate))
        {
            return (config, new(ConventionsItem, AutoSetupOutcomes.Kept, Naming(config), "Naming was already set (by a person, or by the add step from the same history); it was left as it is."));
        }

        var stated = InstructionFiles.FirstOrDefault(f => input.ReadFile(f) is { } text && ConventionalMention.IsMatch(text));
        if (input.History is null || input.History.CommitSubjects.Count == 0)
        {
            if (stated is null)
            {
                return (config, new(ConventionsItem, AutoSetupOutcomes.Kept, Naming(config), "The repository has no git history to learn naming from, so Autopilot's defaults are used."));
            }
        }

        var detected = input.History is null ? null : ConventionDetector.Detect(CleanHistory(input.History));
        var reasons = new List<string>();
        string? branch = null, commit = null, prTitle = null;

        if (detected is { HasHistory: true, BranchPattern: var b } && b.Confidence >= Sure)
        {
            var t = b.Value.Replace("<id>", "{id}", StringComparison.Ordinal).Replace("<slug>", "{slug}", StringComparison.Ordinal);
            if (t.Contains("{id}", StringComparison.Ordinal) && NamingTemplates.Validate("branchTemplate", t, requireId: true).Count == 0)
            {
                branch = t;
                reasons.Add($"branches: {Seen(b)}");
            }
        }

        if (stated is not null)
        {
            commit = "{type}: {subject}";
            reasons.Add($"commits: {stated} asks for Conventional Commits");
        }
        else if (detected is { HasHistory: true } && Template(detected.CommitPattern, "{subject}") is { } c)
        {
            commit = c;
            reasons.Add($"commits: {Seen(detected.CommitPattern)}");
        }

        if (detected is { HasHistory: true } && Template(detected.PullRequestTitlePattern, "{title}") is { } p)
        {
            prTitle = p;
            reasons.Add($"pull request titles: {Seen(detected.PullRequestTitlePattern)}");
        }

        var questions = new List<string>();
        if (detected is { HasHistory: true })
        {
            if (branch is null && detected.BranchPattern is { } ub && Uncertain(ub))
            {
                var t = ub.Value.Replace("<id>", "{id}", StringComparison.Ordinal).Replace("<slug>", "{slug}", StringComparison.Ordinal);
                if (t.Contains("{id}", StringComparison.Ordinal) && NamingTemplates.Validate("branchTemplate", t, requireId: true).Count == 0)
                {
                    questions.Add($"branches look like {Seen(ub)}: use \"{t}\"?");
                }
            }

            if (commit is null && Uncertain(detected.CommitPattern) && Template(detected.CommitPattern, "{subject}", 0) is { } uc)
            {
                questions.Add($"commits look like {Seen(detected.CommitPattern)}: use \"{uc}\"?");
            }

            if (prTitle is null && Uncertain(detected.PullRequestTitlePattern) && Template(detected.PullRequestTitlePattern, "{title}", 0) is { } up)
            {
                questions.Add($"pull request titles look like {Seen(detected.PullRequestTitlePattern)}: use \"{up}\"?");
            }
        }

        if (questions.Count > 0)
        {
            var applied = branch is not null || commit is not null || prTitle is not null;
            config = config with { BranchTemplate = branch, CommitTemplate = commit, PrTitleTemplate = prTitle };
            var taken = applied ? "Taken from the repository: " + string.Join("; ", reasons) + ". " : string.Empty;
            return (config, new(ConventionsItem, AutoSetupOutcomes.NeedsPerson, Naming(config),
                $"{taken}Not sure enough to apply (set it in Settings, or skip): {string.Join("; ", questions)}"));
        }

        if (branch is null && commit is null && prTitle is null)
        {
            var why = detected is null
                ? "The repository has no git history to learn naming from"
                : $"No pattern reaches {Sure:P0} of the history (most common: branches {Seen(detected.BranchPattern)}; commits {Seen(detected.CommitPattern)})";
            return (config, new(ConventionsItem, AutoSetupOutcomes.Kept, Naming(config), $"{why}, so Autopilot's defaults are used. A separate branch prefix for agent branches is a safe default."));
        }

        config = config with { BranchTemplate = branch, CommitTemplate = commit, PrTitleTemplate = prTitle };
        return (config, new(ConventionsItem, AutoSetupOutcomes.Applied, Naming(config), "Taken from the repository: " + string.Join("; ", reasons) + ". The rest keeps Autopilot's defaults."));
    }

    private static bool Uncertain(ConventionFinding f) => f.Confidence >= Ask && f.Confidence < Sure;

    private static string? Template(ConventionFinding f, string text, double minimum = Sure)
    {
        if (f.Confidence < minimum) return null;
        return f.Value switch
        {
            ConventionDetector.CommitIdSubject => "#{id} " + text,
            ConventionDetector.CommitConventional => "{type}: " + text,
            _ => null,
        };
    }

    private static string Seen(ConventionFinding f) =>
        f.Matched is { } m && f.Total is { } t
            ? $"\"{f.Value}\" in {m} of {t}" + (f.Examples.Count > 0 ? $" (e.g. \"{f.Examples[0]}\")" : string.Empty)
            : $"\"{f.Value}\"";

    private static string Naming(AutopilotConfig config) =>
        $"Branch {NamingTemplates.EffectiveBranchTemplate(config)}; commit {(string.IsNullOrWhiteSpace(config.CommitTemplate) ? "plain subject" : config.CommitTemplate)}; pull request title {NamingTemplates.EffectivePrTitleTemplate(config)}.";

    private static (AutopilotConfig, AutoSetupDecision) RepoAssetsDecision(AutopilotConfig config, IReadOnlyList<RepoAsset> assets, Func<string, string?> read, bool chosen)
    {
        var current = config.RepoAssets ?? Config.RepoAssets.None;
        var rules = assets.Where(a => a.Group == RepoAssetGroup.RulesAndInstructions).ToList();
        var skills = assets.Count(a => a.Group == RepoAssetGroup.SkillsAndCommands);
        var settings = assets.Count(a => a.Group == RepoAssetGroup.McpConfigAndSettings);
        var off = OffText(skills, settings);
        if (chosen || current != Config.RepoAssets.None || config.RepoAssetFiles.Count > 0)
        {
            return (config, new(RepoAssetsItem, AutoSetupOutcomes.Kept, $"repoAssets is \"{current}\".", "A person already chose which repository files the agent sees; it was left as it is."));
        }

        if (rules.Count == 0)
        {
            return (config, new(RepoAssetsItem, AutoSetupOutcomes.Kept, "repoAssets stays \"none\".", $"The repository has no rule files. {off}".Trim()));
        }

        var secrets = rules.Where(r => read(r.RelativePath) is { } text && HoldsSecret(text)).Select(r => r.RelativePath).ToList();
        if (secrets.Count > 0)
        {
            return (config, new(RepoAssetsItem, AutoSetupOutcomes.NeedsPerson, "repoAssets stays \"none\".",
                $"{string.Join(", ", secrets)} looks like it holds a secret (a token, key or password). Rule files go into every prompt, so they stay off until a person checks them in Settings."));
        }

        var total = rules.Sum(r => r.SizeBytes);
        if (total > MaxRulesBytes)
        {
            return (config, new(RepoAssetsItem, AutoSetupOutcomes.NeedsPerson, "repoAssets stays \"none\".",
                $"The {rules.Count} rule files are {total / 1024} KB together, more than {MaxRulesBytes / 1024} KB; they would go into every prompt. Choose in Settings, or list the files you want under \"context\"."));
        }

        config = config with { RepoAssets = Config.RepoAssets.Rules };
        var names = string.Join(", ", rules.Take(5).Select(r => r.RelativePath)) + (rules.Count > 5 ? $" and {rules.Count - 5} more" : string.Empty);
        return (config, new(RepoAssetsItem, AutoSetupOutcomes.Applied, $"repoAssets is \"{Config.RepoAssets.Rules}\": the agent reads {names}.",
            $"These are the repository's own instructions ({total / 1024} KB) and none looks like it holds a secret. {off} Review changes to these files like code: they steer the agent.".Replace("  ", " ")));
    }

    /// <summary>
    /// True when a rule file holds a token, key, connection string or credential rule, or a key=value pair whose value is
    /// secret-shaped (no spaces, 16 or more characters, letters and digits). Words such as "secret" or "token" in prose do not count.
    /// Fails closed: a pattern that times out counts as a secret.
    /// </summary>
    internal static bool HoldsSecret(string text)
    {
        try
        {
            var redacted = SecretRedactor.Redact(text);
            if (SecretMarks.Any(redacted.Contains) || redacted.Contains(SecretRedactor.Unprocessable, StringComparison.Ordinal))
            {
                return true;
            }

            return KeyValue.Matches(text).Any(m => SecretShaped(m.Groups["val"].Value));
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static bool SecretShaped(string value)
    {
        var v = value.Trim('"', '\'');
        return v.Length >= 16 && !v.Any(char.IsWhiteSpace) && v.Any(char.IsLetter) && v.Any(char.IsDigit);
    }

    private static string OffText(int skills, int settings)
    {
        var parts = new List<string>();
        if (skills > 0) parts.Add($"{skills} skill, command or agent files stay off: they can run scripts.");
        if (settings > 0) parts.Add($"{settings} MCP config or settings files are never applied: they can run commands and hooks.");
        return string.Join(" ", parts);
    }

    private static AutoSetupDecision? StyleRule(AutopilotConfig config, IReadOnlyList<RepoAsset> assets)
    {
        if (config.RepoAssets == Config.RepoAssets.None) return null;
        var own = assets.FirstOrDefault(a => a.Group == RepoAssetGroup.RulesAndInstructions
            && StyleRulePaths.Contains(a.RelativePath, StringComparer.OrdinalIgnoreCase));
        return own is null
            ? null
            : new(StyleRuleItem, AutoSetupOutcomes.Kept, $"The repository's own code style rule {own.RelativePath} is on for the agent.",
                "A generated Code style rule would repeat or contradict it, so none is proposed for acceptance.");
    }
}
