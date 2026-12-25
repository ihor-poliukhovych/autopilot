using System.Text.RegularExpressions;

namespace Autopilot.Core.Config;

/// <summary><c>intake</c>: where tasks come from besides a person. Everything is off by default.</summary>
public sealed record IntakeConfig
{
    public GithubIntakeConfig Github { get; init; } = new();

    public AzureDevOpsIntakeConfig AzureDevOps { get; init; } = new();

    /// <summary>Ready tasks of an HTTP task source (ADR 0261). Trusted from it: which tasks are ready, their number, title, text, acceptance tests and link, claims and withdrawals, and a person's comment as an answer. Not trusted: its labels except bug and idea, and its text is quoted data; no gate limit, model, permission or setting comes from it.</summary>
    public HttpIntakeConfig Http { get; init; } = new();
}

/// <summary>
/// <c>intake.http</c>: ready tasks of a task source that speaks the HTTP contract of ADR 0261 are claimed and imported.
/// Off by default. The bearer token is never a setting: <see cref="TokenEnvVar"/> only names the environment variable
/// that holds it.
/// </summary>
public sealed partial record HttpIntakeConfig
{
    public const int DefaultIntervalSeconds = 60;
    public const int MinIntervalSeconds = 5;
    public const int MaxIntervalSeconds = 24 * 60 * 60;
    public const int DefaultLeaseSeconds = 900;
    public const int MinLeaseSeconds = 30;
    public const int MaxLeaseSeconds = 24 * 60 * 60;

    public bool Enabled { get; init; }

    /// <summary>The base address of the source: https, or http only for this machine itself, such as <c>http://localhost:8080/api/task-source/v1</c>. The token is sent there and nowhere else; redirects are not followed.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; init; }

    /// <summary>The project's name in the source.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Project { get; init; }

    /// <summary>The name of the environment variable that holds the bearer token. It starts with AUTOPILOT_TASKSOURCE_, so the settings can name no other secret.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? TokenEnvVar { get; init; }

    /// <summary>This machine's name in the source's claims.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Runner { get; init; }

    public int IntervalSeconds { get; init; } = DefaultIntervalSeconds;

    public int LeaseSeconds { get; init; } = DefaultLeaseSeconds;

    /// <summary>As <see cref="GithubIntakeConfig.AutoQueue"/> (ADR 0116): null behaves as <c>master</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AutoQueue { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveAutoQueue => AutoQueue ?? IntakeAutoQueue.Master;

    /// <summary>True when the intake is on and names the source, the project, this runner and the token variable.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsComplete =>
        Enabled && !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(Project)
        && !string.IsNullOrWhiteSpace(Runner) && !string.IsNullOrWhiteSpace(TokenEnvVar);

    /// <summary>
    /// The only variables that may hold the token. The prefix keeps the settings from sending another secret, and no
    /// <c>AUTOPILOT_</c> variable reaches an agent's process.
    /// </summary>
    public const string TokenEnvVarPrefix = "AUTOPILOT_TASKSOURCE_";

    public static bool IsTokenEnvVar(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Trim().StartsWith(TokenEnvVarPrefix, StringComparison.Ordinal) && EnvVarPattern().IsMatch(text.Trim());

    /// <summary>An absolute https address (http only for this machine itself) without user info.</summary>
    public static bool IsUrl(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var uri) && string.IsNullOrEmpty(uri.UserInfo)
        && Autopilot.Core.Net.OutboundHostGuard.IsAllowed(uri, uri.Host);

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,99}$")]
    private static partial Regex EnvVarPattern();
}

/// <summary>
/// <c>intake.azureDevOps</c>: for a project whose tasks come from Azure DevOps, the work items of its query are imported,
/// triaged and offered to the pool on a schedule (ADR 0175). Off by default. The query is the project's own
/// (<c>modules.workItems</c>); the intake reads Azure DevOps only through the existing import.
/// </summary>
public sealed record AzureDevOpsIntakeConfig
{
    public bool Enabled { get; init; }

    public int IntervalMinutes { get; init; } = GithubIntakeConfig.DefaultIntervalMinutes;

    /// <summary>As <see cref="GithubIntakeConfig.AutoQueue"/> (ADR 0116): null (the key is absent) behaves as <c>master</c>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AutoQueue { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveAutoQueue => AutoQueue ?? IntakeAutoQueue.Master;
}

/// <summary>
/// <c>intake.github</c>: open issues of one public repository become tasks in the Inbox. Read with the gh CLI the
/// person is signed in with, or the public REST API; no secret is stored. The intake only reads GitHub; the one write
/// is the comment and close of <see cref="CloseOnMerge"/>, off by default (ADR 0089).
/// </summary>
public sealed partial record GithubIntakeConfig
{
    public const int DefaultIntervalMinutes = 30;
    public const int MinIntervalMinutes = 5;
    public const int MaxIntervalMinutes = 24 * 60;

    public bool Enabled { get; init; }

    /// <summary>The repository as <c>owner/name</c>. Null or blank: nothing is read.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Repository { get; init; }

    /// <summary>An issue is taken in when it carries at least one of these labels.</summary>
    public IReadOnlyList<string> Labels { get; init; } = ["bug", "enhancement"];

    /// <summary>How often the pool loop looks, while the pool runs.</summary>
    public int IntervalMinutes { get; init; } = DefaultIntervalMinutes;

    /// <summary>Comment on the issue and close it when its task is merged to main. Writes with the gh sign-in.</summary>
    public bool CloseOnMerge { get; init; }

    /// <summary>
    /// What happens to an imported task triaged agent-ready (ADR 0110, section 5): <see cref="IntakeAutoQueue.Off"/>,
    /// <see cref="IntakeAutoQueue.AgentReady"/> or <see cref="IntakeAutoQueue.Master"/>. Null (the key is absent) behaves as
    /// <c>master</c>, as before the key existed. This is a per-source key, apart from the project-level <c>autoQueue</c>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? AutoQueue { get; init; }

    /// <summary>The value in effect: the key, or <c>master</c> when it is absent.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string EffectiveAutoQueue => AutoQueue ?? IntakeAutoQueue.Master;

    public static bool IsRepository(string? text) => !string.IsNullOrWhiteSpace(text) && RepositoryPattern().IsMatch(text.Trim());

    public static bool IsLabel(string? text) => !string.IsNullOrWhiteSpace(text) && LabelPattern().IsMatch(text.Trim());

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}/[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}$")]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9 _.:/-]{0,49}$")]
    private static partial Regex LabelPattern();
}

/// <summary>The values of <c>intake.github.autoQueue</c>.</summary>
public static class IntakeAutoQueue
{
    public const string Off = "off";
    public const string AgentReady = "agent-ready";
    public const string Master = "master";

    public static IReadOnlyList<string> All { get; } = [Off, AgentReady, Master];

    public static bool IsValid(string? value) => value is not null && All.Contains(value, StringComparer.Ordinal);
}
