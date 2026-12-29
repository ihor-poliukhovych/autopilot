using Autopilot.Core.Analysis;
using Autopilot.Core.Config;

namespace Autopilot.Core.PullRequests;

/// <summary>
/// The warning for a local publisher (ADR 0147, 0197): the GitHub intake promises the reporter a pull request, and the remote is GitHub, but
/// <c>modules.publisher.type</c> is <c>local</c>, so every draft stays a local branch and nothing is pushed. Shared by
/// <c>autopilot doctor</c>, the Settings page and the setup wizard. It never changes a setting (ADR 0147).
/// </summary>
public static class LocalPublisherWarning
{
    /// <summary>Name of the doctor line.</summary>
    public const string Name = "publisher (local on GitHub)";

    /// <summary>What to do about it.</summary>
    public const string Fix = "Choose the github publisher on the Settings page (publisher card), or set modules.publisher.type to \"github\"; drafts made before the switch are published with: autopilot publish <id>.";

    /// <summary>True when the GitHub intake (or closeOnMerge) is on and the publisher is local. The remote is checked apart.</summary>
    public static bool IntakeNeedsPullRequests(AutopilotConfig config) =>
        config is not null
        && string.Equals(config.Modules.Publisher.Type, "local", StringComparison.OrdinalIgnoreCase)
        && (config.Intake.Github.Enabled || config.Intake.Github.CloseOnMerge);

    /// <summary>The warning for a config and the address of its remote; null when there is nothing to warn about.</summary>
    public static string? For(AutopilotConfig config, string? remoteName, string? remoteUrl)
    {
        if (!IntakeNeedsPullRequests(config) || string.IsNullOrWhiteSpace(remoteUrl))
        {
            return null;
        }

        var info = RemoteUrl.Parse(string.IsNullOrWhiteSpace(remoteName) ? "origin" : remoteName, remoteUrl.Trim());
        return info.Kind == RemoteUrl.GitHub
            ? "The GitHub intake is on and the remote is GitHub, but modules.publisher.type is \"local\": every draft stays a local branch (autopilot/<id>) and nothing is pushed, so no pull request is opened and the reporter's issue is not closed."
            : null;
    }

    /// <summary>True when the publisher pushes the branch (anything but local), so "PRs go to main" is true.</summary>
    public static bool PublisherPushes(AutopilotConfig config) =>
        !string.Equals(config.Modules.Publisher.Type, "local", StringComparison.OrdinalIgnoreCase);

    /// <summary>The words for a draft that was not pushed.</summary>
    public static string NotPushed(string branch) => $"local branch {branch}, not pushed";
}
