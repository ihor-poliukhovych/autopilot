using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

// A base run that failed because of the computer is repeated, never cached and never compared with (ADR 0346).
public sealed partial class GateFactsCollector
{
    /// <summary>
    /// The base failed from the environment, and again when it was repeated: there is nothing to compare the branch with. The gate
    /// stops like on a timeout (ADR 0034), so the change is neither refused nor let through.
    /// </summary>
    private static void ThrowIfEnvironment(CheckoutRun run, StringBuilder log)
    {
        if (run.Environment is { } cause)
        {
            var message = GateTimeout.EnvironmentMessage(cause);
            log.AppendLine(message);
            throw new GateTimedOutException(message, log.ToString());
        }
    }

    private static void NoteRepeat(string label, string cause, StringBuilder log)
    {
        var text = $"infrastructure failure: {cause}; the run says nothing about the code, so it is repeated once";
        log.AppendLine($"== {label}: {text}");
        GateProgress.Current?.Note($"{label} {text}");
    }

    /// <summary>
    /// Whether two names are one test. <paramref name="name"/> may lack the arguments of a theory case or the class, as
    /// <see cref="TrxTestCounts.FailedTests"/> gives it.
    /// </summary>
    internal static bool SameTest(string name, string full)
    {
        var paren = full.IndexOf('(', StringComparison.Ordinal);
        var bare = (paren > 0 ? full[..paren] : full).Trim();
        return name == full || name == bare || bare.EndsWith("." + name, StringComparison.Ordinal);
    }

    /// <summary>The cause when one command of a run of the new tests failed from the environment, else null.</summary>
    private static string? EnvironmentOf(ProcessResult test, string results)
    {
        try
        {
            return new CheckoutRun(true, test.Succeeded, TrxTestCounts.Read(results, DateTime.MinValue), null, test, string.Empty).Environment;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return BaseRunProof.SaysHostCrashed(test.Output) ? BaseRunProof.HostCrashCause : null;
        }
    }

    /// <summary>
    /// What the base run of the new tests says about one class. A test that failed from the environment does not prove the change,
    /// also when the same test failed in another way too.
    /// </summary>
    private static BaseTestOutcome OutcomeOf(string className, IReadOnlyList<string> failed, TrxCounts counts, bool filtered)
    {
        static bool Names(string test, string name)
        {
            var paren = test.IndexOf('(', StringComparison.Ordinal);
            var head = paren > 0 ? test[..paren] : test;
            return head.StartsWith(name + ".", StringComparison.Ordinal) || head.Contains("." + name + ".", StringComparison.Ordinal);
        }
        var environment = counts.FailedDetails?.Where(d => d.Environment is not null).Select(d => d.Name).ToList() ?? [];
        var own = failed.Where(n => Names(n, className)).ToList();
        if (own.Any(n => !environment.Any(e => SameTest(n, e))))
        {
            return BaseTestOutcome.FailsOnBase;
        }

        // The project's filter can leave a class out. It then has no result, which is not the same as a class that passes.
        return own.Count > 0 ? BaseTestOutcome.EnvironmentOnBase
            : filtered && counts.Names?.Any(n => Names(n, className)) != true ? BaseTestOutcome.NotRunOnBase
            : BaseTestOutcome.PassesOnBase;
    }
}
