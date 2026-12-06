using Autopilot.Core.Evals;

namespace Autopilot.Core.Pool;

/// <summary>
/// What the pool says when an agent run ends in an error: the first useful line of the error, and whether it comes
/// from the machine (not signed in, claude missing, usage limit), where every later task would fail the same way.
/// </summary>
public static class AgentFailure
{
    private const int MaxLength = 240;

    /// <summary>The reason, whether the machine is to blame (the run stops once) and whether signing in again may fix it.</summary>
    public sealed record Info(string Reason, bool Environment, bool SignIn);

    public static Info Describe(string? message, AgentFailureKind? kind = null)
    {
        if (InfrastructureErrors.ClassifyKind(kind, message) is { } reason)
        {
            return new Info(reason, true, InfrastructureErrors.IsAccountProblem(reason));
        }

        return new Info(FirstUsefulLine(message), false, false);
    }

    /// <summary>The first line that says something: not empty and not a stack frame. A fixed text when the output is empty.</summary>
    public static string FirstUsefulLine(string? message)
    {
        foreach (var raw in (message ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("at ", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
            {
                continue;
            }

            return line.Length > MaxLength ? line[..MaxLength] + "…" : line;
        }

        return "The agent ended with an error and no output.";
    }
}
