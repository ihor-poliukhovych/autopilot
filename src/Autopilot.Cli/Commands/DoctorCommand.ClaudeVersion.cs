using Autopilot.Core.Evals;

namespace Autopilot.Cli.Commands;

public static partial class DoctorCommand
{
    /// <summary>Name of the doctor line about the installed Claude Code version.</summary>
    public const string ClaudeVersionCheckName = "claude version";

    /// <summary>
    /// A warning when the installed Claude Code (the detail of its passed tool check) is outside the range with fixtures and
    /// contract tests, <see cref="TestedClaudeCode"/>; null when it is inside, when the check failed or names no version.
    /// Autopilot reads the usage limit, reset time and sign-in errors from the CLI's own wording, so an untested version
    /// may stop being understood.
    /// </summary>
    public static CheckResult? ClaudeVersionCheck(CheckResult claude)
    {
        ArgumentNullException.ThrowIfNull(claude);
        if (claude.Status != CheckStatus.Ok)
        {
            return null;
        }

        if (TestedClaudeCode.LacksOnFailure(claude.Detail))
        {
            return new CheckResult(CheckStatus.Warn, ClaudeVersionCheckName,
                $"{claude.Detail}: {TestedClaudeCode.HookFailureWarning}. The oldest tested version is {TestedClaudeCode.Oldest}",
                "Update Claude Code (claude update).");
        }

        return TestedClaudeCode.Compare(claude.Detail) switch
        {
            TestedClaudeCode.Position.Newer => new CheckResult(CheckStatus.Warn, ClaudeVersionCheckName,
                $"{claude.Detail} is newer than the newest tested version {TestedClaudeCode.Newest}; its usage limit and sign-in wording may not be recognised",
                "Check that a usage limit still pauses the pool; then add fixtures for the new version and raise TestedClaudeCode.Newest."),
            TestedClaudeCode.Position.Older => new CheckResult(CheckStatus.Warn, ClaudeVersionCheckName,
                $"{claude.Detail} is older than the oldest tested version {TestedClaudeCode.Oldest}; its usage limit and sign-in wording may not be recognised",
                "Update Claude Code (claude update)."),
            _ => null,
        };
    }
}
