using System.Text.Json;
using Autopilot.Core.Intake;

namespace Autopilot.Core.PullRequests;

/// <summary>The state of the CI checks of one pull request (ADR 0236).</summary>
public enum CiState
{
    /// <summary>At least one check, and every check finished green.</summary>
    Green,

    /// <summary>A check is still running or queued.</summary>
    Pending,

    /// <summary>A check failed, timed out or was cancelled.</summary>
    Red,

    /// <summary>No pull request, no check, or the checks could not be read: nothing proves the change is green.</summary>
    Missing,
}

/// <summary>What a <see cref="ICiChecksSource"/> found. <see cref="Detail"/> is the sentence a person reads.</summary>
public sealed record CiStatus(CiState State, string Detail)
{
    public bool IsGreen => State == CiState.Green;
}

/// <summary>Reads the CI checks of the pull request of a task branch. Used only when <c>gate.scope</c> is <c>ci</c>.</summary>
public interface ICiChecksSource
{
    Task<CiStatus> ReadAsync(string taskBranch, CancellationToken ct);
}

/// <summary>Reads the checks with <c>gh pr view &lt;branch&gt; --json state,statusCheckRollup</c>. Read only; no token is read or stored.</summary>
public sealed class GhCliCiChecksSource(string workingDirectory, string? ghPath = null, TimeSpan? timeout = null, GhProcessRun? run = null) : ICiChecksSource
{
    public async Task<CiStatus> ReadAsync(string taskBranch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(taskBranch) || taskBranch.StartsWith('-'))
        {
            return new CiStatus(CiState.Missing, "the task branch has no usable name");
        }

        var result = await (run ?? Autopilot.Core.Process.ProcessRunner.RunAsync)(ghPath ?? "gh",
            ["pr", "view", taskBranch, "--json", "state,statusCheckRollup"], workingDirectory, timeout ?? TimeSpan.FromSeconds(60),
            new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return new CiStatus(CiState.Missing, result.TimedOut ? "gh did not answer in time" : "gh could not read the pull request of the branch");
        }

        try
        {
            return Parse(result.StandardOutput);
        }
        catch (JsonException)
        {
            return new CiStatus(CiState.Missing, "gh gave an answer that is not JSON");
        }
    }

    /// <summary>Green only when the pull request is open (or merged) and has at least one check and all of them ended green or neutral.</summary>
    public static CiStatus Parse(string viewJson)
    {
        using var doc = JsonDocument.Parse(viewJson);
        var root = doc.RootElement;
        if (!root.TryGetProperty("statusCheckRollup", out var rollup) || rollup.ValueKind != JsonValueKind.Array || rollup.GetArrayLength() == 0)
        {
            return new CiStatus(CiState.Missing, "the pull request has no CI checks");
        }

        var red = new List<string>();
        var pending = new List<string>();
        foreach (var check in rollup.EnumerateArray())
        {
            var name = Text(check, "name") is { Length: > 0 } n ? n : Text(check, "context");
            if (Text(check, "__typename").Equals("StatusContext", StringComparison.OrdinalIgnoreCase))
            {
                switch (Text(check, "state"))
                {
                    case "SUCCESS": break;
                    case "PENDING" or "EXPECTED": pending.Add(name); break;
                    default: red.Add(name); break;
                }

                continue;
            }

            if (!Text(check, "status").Equals("COMPLETED", StringComparison.OrdinalIgnoreCase))
            {
                pending.Add(name);
                continue;
            }

            if (Text(check, "conclusion") is not ("SUCCESS" or "NEUTRAL" or "SKIPPED"))
            {
                red.Add(name);
            }
        }

        return red.Count > 0 ? new CiStatus(CiState.Red, $"CI is red: {string.Join(", ", red)}")
            : pending.Count > 0 ? new CiStatus(CiState.Pending, $"CI is still running: {string.Join(", ", pending)}")
            : new CiStatus(CiState.Green, $"CI is green ({rollup.GetArrayLength()} checks)");
    }

    private static string Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
}
