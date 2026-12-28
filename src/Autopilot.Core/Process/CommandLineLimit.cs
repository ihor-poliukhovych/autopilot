namespace Autopilot.Core.Process;

/// <summary>
/// How long a command line may be. cmd.exe takes 8191 characters and refuses a longer line without starting it (issue 973).
/// The limit is used on every system, so a plan and its cached base result are the same everywhere.
/// </summary>
public static class CommandLineLimit
{
    /// <summary>The longest command line built from a test filter; the rest of cmd's 8191 is room for the TRX logger and results folder added later.</summary>
    public const int MaxCommandLength = 8191 - 400;

    /// <summary>What cmd.exe prints (in English) for a line it does not start.</summary>
    public const string Refusal = "The command line is too long.";

    /// <summary>Whether a line of the output is the shell's refusal.</summary>
    public static bool Refused(string? output) =>
        output is not null && output.Split('\n').Any(l => l.Trim() == Refusal);
}
