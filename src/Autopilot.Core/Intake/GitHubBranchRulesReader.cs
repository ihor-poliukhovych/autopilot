using System.ComponentModel;
using System.Text.Json;
using Autopilot.Core.Process;

namespace Autopilot.Core.Intake;

/// <summary>
/// Reads how many approving reviews a GitHub branch needs before a pull request can merge (rulesets and classic protection).
/// Read only. Throws <see cref="IntakeReadException"/> when the rules cannot be read.
/// </summary>
public interface IGitHubBranchRulesReader
{
    /// <summary>The largest number of approving reviews any rule requires for <paramref name="branch"/>; 0 when none does.</summary>
    Task<int> RequiredApprovalsAsync(string owner, string repository, string branch, CancellationToken ct);
}

/// <summary>Reads with <c>gh api</c> (GET only; no write method is ever passed).</summary>
public sealed class GhCliBranchRulesReader(
    Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run = null) : IGitHubBranchRulesReader
{
    public async Task<int> RequiredApprovalsAsync(string owner, string repository, string branch, CancellationToken ct)
    {
        var path = $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repository)}";
        var escaped = Uri.EscapeDataString(branch);
        var rules = await RunAsync([$"{path}/rules/branches/{escaped}"], ct).ConfigureAwait(false);
        if (!rules.Succeeded)
        {
            throw new IntakeReadException(rules.TimedOut ? "gh did not answer in time." : $"gh could not read the rules of {owner}/{repository}: {FirstLine(rules)}");
        }

        var approvals = FromRules(rules.StandardOutput);

        // Classic protection is read when it can be: a 404 means none, a 403 means no access; neither ends the check.
        var classic = await RunAsync([$"{path}/branches/{escaped}/protection"], ct).ConfigureAwait(false);
        return classic.Succeeded ? Math.Max(approvals, FromClassic(classic.StandardOutput)) : approvals;
    }

    public static int FromRules(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return 0;
        }

        using var document = JsonDocument.Parse(json);
        var most = 0;
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        foreach (var rule in document.RootElement.EnumerateArray())
        {
            if (rule.TryGetProperty("type", out var type) && type.GetString() == "pull_request"
                && rule.TryGetProperty("parameters", out var p) && p.ValueKind == JsonValueKind.Object
                && p.TryGetProperty("required_approving_review_count", out var count) && count.TryGetInt32(out var n))
            {
                most = Math.Max(most, n);
            }
        }

        return most;
    }

    public static int FromClassic(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return 0;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("required_pull_request_reviews", out var reviews) && reviews.ValueKind == JsonValueKind.Object
            && reviews.TryGetProperty("required_approving_review_count", out var count) && count.TryGetInt32(out var n)
                ? n
                : 0;
    }

    private async Task<ProcessResult> RunAsync(string[] endpoint, CancellationToken ct)
    {
        // "gh api <path>" is a GET unless -X/--method or a field is given; none is.
        IReadOnlyList<string> args = ["api", .. endpoint];
        try
        {
            return run is not null
                ? await run(args, ct).ConfigureAwait(false)
                : await ProcessRunner.RunAsync("gh", args, Path.GetTempPath(), TimeSpan.FromSeconds(60),
                    new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
        }
        catch (Win32Exception ex)
        {
            throw new IntakeReadException($"The gh CLI could not be started ({ex.Message}).");
        }
    }

    private static string FirstLine(ProcessResult result)
    {
        var text = (string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError).Trim();
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length == 0 ? "no message" : line.Length > 200 ? line[..200] : line;
    }
}
