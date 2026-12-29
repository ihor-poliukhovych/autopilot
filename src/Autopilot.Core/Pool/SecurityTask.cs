namespace Autopilot.Core.Pool;

/// <summary>
/// The one rule for "this task is about security" (ADR 0307): it has the label <c>security</c>, or its title or body uses a
/// word of security or authentication. The triage prompt and the hold before the merge use it; the pool master reads the label
/// through it and leaves the words to its own judgement.
/// </summary>
internal static class SecurityTask
{
    public static bool IsLabelled(IReadOnlyList<string>? labels) =>
        labels?.Contains(AlreadyDoneClose.SecurityLabel, StringComparer.OrdinalIgnoreCase) == true;

    public static bool Is(string title, string body, IReadOnlyList<string>? labels) =>
        IsLabelled(labels) || MasterGuard.IsSecurityOrAuth(title + "\n" + body);
}
