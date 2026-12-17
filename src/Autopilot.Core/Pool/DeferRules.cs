using System.Text.RegularExpressions;

namespace Autopilot.Core.Pool;

/// <summary>
/// Autopilot mode: the only reasons a question stays with a person (ADR 0207). The first five are what the master may name;
/// the others are set by code. They are also the categories of the weekly counts on the Inbox.
/// </summary>
public static class DeferRules
{
    public const string None = "none";
    public const string Security = "security";
    public const string Money = "money";
    public const string OutsideWrite = "outside-write";
    public const string ProposedAdr = "proposed-adr";
    public const string Ambiguous = "ambiguous";

    /// <summary>A category of alwaysAsk that is in stayHuman.</summary>
    public const string AlwaysAsk = "always-ask";
    public const string Irreversible = "irreversible";
    public const string PersonOnly = "person-only";
    public const string DoneCheck = "done-check";

    private const string Loosen = @"(?:loosen|relax|weaken|disabl|skip|bypass|remov|drop|lower|ignor|exempt|allow[- ]?list|white[- ]?list|turn(?:ing|ed|s)? off|switch(?:ing|ed|es)? off)\w*";

    private const string Guarded = @"(?:secret[- ](?:detector|scan\w*|check)|detector|merge gate|gate|risk[- ]paths?|protected[- ]paths?|security (?:check|rule)s?|sandbox|safety net|stayHuman|alwaysAsk)";

    private static readonly Regex Loosening = new(
        $@"\b{Loosen}\b[^.?!\n]{{0,80}}?\b{Guarded}\b|\b{Guarded}\b[^.?!\n]{{0,80}}?\b{Loosen}\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    /// <summary>True when one sentence speaks of loosening a check of the gate, the secret detector or a path list.</summary>
    public static bool LoosensACheck(string text) => Loosening.IsMatch(text);
}
