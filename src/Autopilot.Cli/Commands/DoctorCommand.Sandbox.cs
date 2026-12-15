namespace Autopilot.Cli.Commands;

public static partial class DoctorCommand
{
    /// <summary>
    /// The doctor line when <c>sandbox.runAs</c> is not set: build, test and gate commands, and with them code the agent wrote,
    /// run as the person. They get a fake profile folder without the person's sign-ins (ADR 0184), which is not an OS boundary.
    /// </summary>
    public static CheckResult SandboxOffCheck() => new(CheckStatus.Warn, "sandbox",
        "sandbox.runAs is not set: build, test and gate commands run as you, with a fake profile folder (no %USERPROFILE%, %APPDATA%, "
        + "%LOCALAPPDATA%), not as another account; code the agent wrote can still reach what your account can reach",
        "On Windows set sandbox.runAs to a second account (docs/adr/0109); elsewhere run Autopilot as a user that has no sign-ins you mind losing.");
}
