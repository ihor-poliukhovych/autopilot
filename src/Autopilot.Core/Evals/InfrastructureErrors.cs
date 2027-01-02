namespace Autopilot.Core.Evals;

/// <summary>
/// Recognises errors that come from the machine rather than from the agent's work: Claude Code is not
/// signed in, the subscription's usage limit is reached, a program could not start, the policy hook did
/// not run. Every later run would fail the same way, so the eval stops instead of using up the runs.
/// </summary>
public static class InfrastructureErrors
{
    private const string NotSignedIn = "Claude Code is not signed in. Run 'claude' once and sign in, then try again.";
    private const string CouldNotAuthenticate = "Claude Code could not authenticate. Run 'claude' once and sign in, then try again.";

    /// <summary>Start of the message of a failed setup in the implementer's worktree; the gate's own setup message differs.</summary>
    public const string SetupFailedMarker = "Setup of the task worktree failed";

    private static readonly (string Needle, string Reason)[] Patterns =
    [
        ("not logged in", NotSignedIn),
        ("/login", NotSignedIn),
        ("invalid api key", NotSignedIn),
        ("authentication_error", CouldNotAuthenticate),
        ("oauth token", CouldNotAuthenticate),
        ("rate limit", "Claude Code was rate limited. Wait a while, then try again."),
        ("rate_limit", "Claude Code was rate limited. Wait a while, then try again."),
        ("overloaded", "The Claude service is overloaded. Try again later."),
        ("could not start", "A program could not be started (is Claude Code or git installed and on PATH?)."),
        (Git.LockedFolderException.Marker, "A task folder is held by a leftover build server or test host and could not be removed. Wait, end the process that holds it, then try again."),
        ("because it is being used by another process", "A file or folder of a task worktree is held by another process (a leftover build server or test host). Wait, end that process, then try again."),
        (SetupFailedMarker, "The setup command (commands.setup) failed in the task's worktree. Fix it or the environment, then try again."),
        ("the policy hook did not run", "The policy hook did not run, so agent runs cannot be trusted. Run 'autopilot doctor'."),
    ];

    /// <summary>A plain-English reason when <paramref name="message"/> is an infrastructure error, otherwise null.</summary>
    public static string? Classify(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        if (PlanEnded.IsPlanEnded(message))
        {
            return PlanEnded.Reason;
        }

        if (UsageLimit.IsUsageLimit(message))
        {
            return UsageLimit.Reason;
        }

        if (Facts.GateTimeout.Reason(message) is { } gateTimeout)
        {
            return gateTimeout;
        }

        foreach (var (needle, reason) in Patterns)
        {
            if (message.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return reason;
            }
        }

        return null;
    }

    /// <summary>
    /// The reason of a failed run: the kind when it says (usage limit, sign-in, policy hook are infrastructure; timeout and
    /// protocol are not), the text check when the kind is null or Other.
    /// </summary>
    public static string? ClassifyRun(AgentRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return ClassifyKind(result.Kind, result.Error);
    }

    /// <summary>Same as <see cref="ClassifyRun"/> for a kind and message that travelled apart from the run result.</summary>
    public static string? ClassifyKind(AgentFailureKind? kind, string? error)
    {
        return kind switch
        {
            AgentFailureKind.UsageLimit => UsageLimit.Reason,
            AgentFailureKind.PlanEnded => PlanEnded.Reason,
            AgentFailureKind.Auth => NotSignedIn,
            AgentFailureKind.Policy => Classify("the policy hook did not run"),
            AgentFailureKind.Timeout or AgentFailureKind.TestLoop or AgentFailureKind.Protocol => null,
            _ => Classify(error),
        };
    }

    /// <summary>
    /// True when <paramref name="reason"/> (a reason this class gave) is about the Claude Code account: a usage limit,
    /// an ended plan or a lost sign-in. Signing in with another account can end such a pause.
    /// </summary>
    public static bool IsAccountProblem(string? reason) => reason is NotSignedIn or CouldNotAuthenticate || EndsByItself(reason);

    /// <summary>True for an account problem that is tried again at a known time without a person: a usage limit or an ended plan (ADR 0349).</summary>
    public static bool EndsByItself(string? reason) => reason is UsageLimit.Reason or PlanEnded.Reason;
}
