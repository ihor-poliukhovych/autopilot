namespace Autopilot.Core.Config;

/// <summary>
/// The approval policy by risk tier (<c>approval.tiers</c>): an ordered list of rules, most sensitive first,
/// first match wins per file. Advice only for now: nothing here blocks, approves or merges.
/// </summary>
public sealed record ApprovalConfig
{
    /// <summary>Empty or missing: <see cref="ApprovalTierRule.Defaults"/>.</summary>
    public IReadOnlyList<ApprovalTierRule> Tiers { get; init; } = [];
}

public sealed record ApprovalTierRule
{
    public const string Docs = "docs";
    public const string Code = "code";
    public const string Sensitive = "sensitive";

    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// How sensitive the tier is; the highest rank among the changed files applies. Unset: the earlier in the
    /// list, the higher (the list order only decides which rule matches a file first).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Rank { get; init; }

    /// <summary>Path globs that select this tier.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    /// <summary>Labels that select this tier.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>Computed risk levels that select this tier (never the agent's own declaration alone lowering a tier).</summary>
    public IReadOnlyList<RiskLevel> Risks { get; init; } = [];

    public int RequiredPeople { get; init; }

    /// <summary>Group names or ids from the tracker; never secrets.</summary>
    public IReadOnlyList<string> RequiredGroups { get; init; } = [];

    public bool BotMayApprove { get; init; }

    /// <summary>Extra approvers when the automated review has open findings.</summary>
    public int EscalateOnFindings { get; init; }

    public static IReadOnlyList<ApprovalTierRule> Defaults { get; } =
    [
        new()
        {
            Name = Sensitive,
            Rank = 2,
            RequiredPeople = 2,
            RequiredGroups = ["payments"],
            BotMayApprove = false,
            Paths =
            [
                // The policy file and the gate rules: always the most sensitive tier.
                ".autopilot/**", "**/autopilot.json", "src/Autopilot.Core/Gate/**", "**/MergeGate*.cs",
                "**/*Billing*/**", "**/*Billing*.*", "**/*Payment*/**", "**/*Payment*.*", "**/*Charge*.*",
                "**/*Auth*/**", "!**/*Author*/**", "**/*Authorit*/**", "**/*Authoriz*/**", "**/*Authoris*/**",
                "**/*Auth*.*", "!**/*Author*.*", "**/*Authorit*.*", "**/*Authoriz*.*", "**/*Authoris*.*",
                "**/*Security*/**", "**/*Security*.*",
                "**/*Secret*/**", "**/*Secret*.*", "**/.env*",
                "**/migrations/**", "**/Migrations/**", "**/*Migration*.*",
                "**/contracts/**", "**/openapi*.*", "**/*.proto",
                "**/infra/**", "**/terraform/**", "**/*.tf",
            ],
        },
        new()
        {
            Name = Docs,
            Rank = 0,
            RequiredPeople = 0,
            BotMayApprove = true,
            Paths = ["docs/**", "**/*.md", "**/*.mdx", "**/*.txt", "README*", "LICENSE*", "**/help/**"],
        },
        new()
        {
            Name = Code,
            Rank = 1,
            RequiredPeople = 1,
            BotMayApprove = false,
            EscalateOnFindings = 1,
            Paths = ["**"],
        },
    ];
}
