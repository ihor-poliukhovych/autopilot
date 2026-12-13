using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Process;
using Autopilot.Core.Sync;

namespace Autopilot.Core.Tasks;

/// <summary>The last commit read for one environment and when it was read (shown in Settings).</summary>
public sealed record DeployedRead(string Environment, string Commit, DateTimeOffset ReadAt);

/// <summary>Keeps the last deployed commit per environment in a small file of the project's workspace folder.</summary>
public sealed class DeployedReadStore(string file)
{
    public IReadOnlyList<DeployedRead> List()
    {
        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<List<DeployedRead>>(File.ReadAllText(file)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public void Save(DeployedRead read)
    {
        var all = List().Where(r => !string.Equals(r.Environment, read.Environment, StringComparison.OrdinalIgnoreCase)).Append(read).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, JsonSerializer.Serialize(all));
    }
}

/// <summary>
/// ADR 0169: the built-in deployed check. For each environment with a <c>verify.deployedCommitCommand</c> it runs the project's
/// command, reads the commit it prints and gives every merged task that waits in Verify the label <c>deployed:&lt;env&gt;</c>
/// and a history line when the task's merge commit is that commit or an ancestor of it. It never sets <c>verified:*</c>
/// and never calls an environment except through the command.
/// </summary>
public sealed class DeployedCheck(
    LocalTaskService tasks, GitClient git, VerifyConfig verify, DeployedReadStore store,
    Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> run, TimeProvider? clock = null)
{
    public const string LabelPrefix = "deployed:";
    private static readonly Regex Hex = new("^[0-9a-fA-F]{7,64}$", RegexOptions.Compiled);

    /// <summary>Runs the check. Returns the log lines (one per failed command, one per labelled task).</summary>
    public async Task<IReadOnlyList<string>> RunAsync(CancellationToken ct = default)
    {
        var lines = new List<string>();
        foreach (var (environment, command) in verify.DeployedCommitCommand ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            var env = environment.Trim().ToLowerInvariant();
            if (command is not { Count: > 0 } || !verify.Checks(env))
            {
                continue;
            }

            var deployed = await ReadAsync(env, command, lines, ct).ConfigureAwait(false);
            if (deployed is null)
            {
                continue;
            }

            store.Save(new DeployedRead(env, deployed, (clock ?? TimeProvider.System).GetUtcNow()));
            await MarkAsync(env, deployed, lines, ct).ConfigureAwait(false);
        }

        return lines;
    }

    private async Task<string?> ReadAsync(string env, IReadOnlyList<string> command, List<string> lines, CancellationToken ct)
    {
        ProcessResult result;
        try
        {
            result = await run(command, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lines.Add($"Deployed check {env}: the command could not run: {ex.Message}");
            return null;
        }

        if (!result.Succeeded)
        {
            lines.Add($"Deployed check {env}: the command {(result.TimedOut ? "timed out" : $"failed with exit code {result.ExitCode.ToString(CultureInfo.InvariantCulture)}")}.");
            return null;
        }

        var text = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        var commit = Hex.IsMatch(text) ? await git.TryGetCommitAsync(text, ct).ConfigureAwait(false) : null;
        if (commit is null)
        {
            lines.Add($"Deployed check {env}: the command printed something that is not a commit of this repository.");
        }

        return commit;
    }

    private async Task MarkAsync(string env, string deployed, List<string> lines, CancellationToken ct)
    {
        var label = LabelPrefix + env;
        var merges = tasks.Events.Since(DateTimeOffset.MinValue)
            .Where(e => e.Event == TaskEventNames.Released && e.TaskNumber is not null && !string.IsNullOrEmpty(e.Commit))
            .GroupBy(e => e.TaskNumber!.Value).ToDictionary(g => g.Key, g => g.Last().Commit!);
        foreach (var task in tasks.List(includeClosed: true).OrderBy(t => t.Number))
        {
            bool Has(string l) => task.Labels.Contains(l, StringComparer.OrdinalIgnoreCase);
            var verified = Has(PipelineLabels.VerifiedProd) || (env == VerifyConfig.Dev && Has(PipelineLabels.VerifiedDev));
            if (verified || Has(label) || !merges.TryGetValue(task.Number, out var merge)
                || !await git.IsAncestorAsync(merge, deployed, ct).ConfigureAwait(false))
            {
                continue;
            }

            tasks.ChangeLabels(task.Number, [label], null);
            tasks.AppendHistory(task.Number, "deployed", $"Deployed on {env} as {deployed[..Math.Min(7, deployed.Length)]}.", deployed);
            lines.Add($"Task {task.Number} is deployed on {env} as {deployed[..Math.Min(7, deployed.Length)]}.");
        }
    }
}

/// <summary>The verified label names the deployed check reads (never writes).</summary>
internal static class PipelineLabels
{
    public const string VerifiedDev = "verified:dev";
    public const string VerifiedProd = "verified:prod";
}
