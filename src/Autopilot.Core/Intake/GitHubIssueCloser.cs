using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Process;

namespace Autopilot.Core.Intake;

/// <summary>The three things Autopilot does with one GitHub issue after its task was merged (ADR 0062).</summary>
public interface IGitHubIssueCloser
{
    Task<bool> IsClosedAsync(string repository, int number, CancellationToken ct);

    Task CommentAsync(string repository, int number, string body, CancellationToken ct);

    Task CloseAsync(string repository, int number, CancellationToken ct);
}

/// <summary>A gh step failed. The message is ours: it never carries output of gh.</summary>
public sealed class GitHubWriteException(string message) : Exception(message);

/// <summary>Starts one process, with the shape of <see cref="ProcessRunner.RunAsync(string, IEnumerable{string}, string, TimeSpan?, IReadOnlyDictionary{string, string?}?, CancellationToken)"/>.</summary>
public delegate Task<ProcessResult> GhProcessRun(
    string fileName,
    IEnumerable<string> arguments,
    string workingDirectory,
    TimeSpan? timeout,
    IReadOnlyDictionary<string, string?>? environment,
    CancellationToken ct);

/// <summary>Writes with the <c>gh</c> CLI the person is already signed in with, arguments passed as a list through the process runner.</summary>
public sealed class GhCliIssueCloser(string? ghPath = null, TimeSpan? timeout = null, GhProcessRun? run = null) : IGitHubIssueCloser
{
    public async Task<bool> IsClosedAsync(string repository, int number, CancellationToken ct)
    {
        var output = await RunAsync("view", repository, number, ["--json", "state"], ct).ConfigureAwait(false);
        try
        {
            using var document = JsonDocument.Parse(output);
            var state = document.RootElement.ValueKind == JsonValueKind.Object ? GhCliIssueReader.Str(document.RootElement, "state") : string.Empty;
            if (state.Equals("CLOSED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (state.Equals("OPEN", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        catch (JsonException)
        {
            // Reported below.
        }

        throw new GitHubWriteException("gh issue view gave no readable state");
    }

    public Task CommentAsync(string repository, int number, string body, CancellationToken ct) =>
        RunAsync("comment", repository, number, ["--body", body], ct);

    public Task CloseAsync(string repository, int number, CancellationToken ct) =>
        RunAsync("close", repository, number, ["--reason", "completed"], ct);

    private async Task<string> RunAsync(string verb, string repository, int number, string[] rest, CancellationToken ct)
    {
        if (!GithubIntakeConfig.IsRepository(repository) || number <= 0)
        {
            throw new GitHubWriteException("not a repository and issue number");
        }

        string[] arguments = ["issue", verb, number.ToString(CultureInfo.InvariantCulture), "--repo", repository, .. rest];
        var result = await (run ?? ProcessRunner.RunAsync)(ghPath ?? "gh", arguments, Path.GetTempPath(), timeout ?? TimeSpan.FromSeconds(60),
            new Dictionary<string, string?> { ["GH_PROMPT_DISABLED"] = "1", ["NO_COLOR"] = "1" }, ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return result.StandardOutput;
        }

        if (result.TimedOut)
        {
            throw new GitHubWriteException($"gh issue {verb} did not answer in time");
        }

        throw new GitHubWriteException(result.ExitCode == -1 && result.StandardError.StartsWith("Could not start", StringComparison.Ordinal)
            ? "the gh CLI could not be started"
            : $"gh issue {verb} failed (exit {result.ExitCode.ToString(CultureInfo.InvariantCulture)})");
    }
}
