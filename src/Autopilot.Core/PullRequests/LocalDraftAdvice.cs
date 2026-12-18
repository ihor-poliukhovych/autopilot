using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;

namespace Autopilot.Core.PullRequests;

/// <summary>
/// The warning for a GitHub project whose drafts stay local (task 1134): the GitHub intake or <c>closeOnMerge</c> promises a pull
/// request, the remote is GitHub and <c>modules.publisher.type</c> is "local". Reads only; it never changes a setting (ADR 0147).
/// </summary>
public static class LocalDraftAdvice
{
    /// <summary>Name of the doctor line.</summary>
    public const string CheckName = "publisher: drafts stay local";

    /// <summary>True when the publisher keeps drafts on this computer (local, none or not set).</summary>
    public static bool IsLocal(ModuleConfig? publisher) =>
        publisher is null || string.IsNullOrWhiteSpace(publisher.Type)
        || string.Equals(publisher.Type, "local", StringComparison.OrdinalIgnoreCase)
        || string.Equals(publisher.Type, "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the project promises pull requests through its GitHub intake or closeOnMerge.</summary>
    public static bool IntakePromisesPullRequests(AutopilotConfig config) =>
        config.Intake.Github.Enabled || config.Intake.Github.CloseOnMerge;

    /// <summary>The kind of the configured remote ("github", ...), or null when there is no such remote.</summary>
    public static async Task<string?> RemoteKindAsync(string projectRoot, string remote, GhProcessRun run, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(remote) || remote.StartsWith('-'))
        {
            return null;
        }

        var url = await run("git", ["remote", "get-url", remote], projectRoot, TimeSpan.FromSeconds(30),
            new Dictionary<string, string?> { ["GIT_TERMINAL_PROMPT"] = "0", ["LC_ALL"] = "C" }, ct).ConfigureAwait(false);
        return url.Succeeded ? RemoteUrl.Parse(remote, url.StandardOutput.Trim()).Kind : null;
    }

    /// <summary>The warning, or null when there is nothing to warn about.</summary>
    public static string? Warning(AutopilotConfig config, string? remoteKind) =>
        IsLocal(config.Modules.Publisher) && IntakePromisesPullRequests(config) && string.Equals(remoteKind, RemoteUrl.GitHub, StringComparison.Ordinal)
            ? "The GitHub intake promises a pull request, but modules.publisher.type is \"local\": every draft stays a local branch and nothing is pushed. "
              + "Choose the GitHub publisher in Settings (\"Where drafts go\"), or turn the intake off. Drafts made earlier can be published with 'autopilot publish <id>'."
            : null;
}
