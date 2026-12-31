using Autopilot.Core.Config;
using Autopilot.Core.Process;
using Autopilot.Core.Redaction;

namespace Autopilot.Core.Tasks;

/// <summary>What one run of a project's check did to a task.</summary>
public sealed record VerifyCheckOutcome(int Task, string Environment, bool Passed, string Line);

/// <summary>
/// Runs the project's own check (<c>verify.checkCommand</c>) for a task that is deployed to an environment (ADR 0170). No agent
/// runs: the command is the project's. Pass: <c>verified:&lt;env&gt;</c> (and <c>verified:dev</c> with prod). Fail or timeout:
/// <c>verify-failed:&lt;env&gt;</c> and a history line with the redacted end of the output. Autopilot never deploys.
/// </summary>
public sealed class VerifyCheckRunner(LocalTaskService tasks, VerifyConfig config, string workingDirectory, Func<int, string?>? mergeCommitOf = null)
{
    public const string DeployedPrefix = "deployed:";
    public const string VerifiedPrefix = "verified:";
    public const string FailedPrefix = "verify-failed:";
    public const string HistoryKind = "verify";
    public const int OutputTailChars = 1500;

    /// <summary>Runs the check once for each task that is deployed, has a check for that environment and has neither result yet.</summary>
    public async Task<IReadOnlyList<VerifyCheckOutcome>> RunDueAsync(CancellationToken ct)
    {
        var outcomes = new List<VerifyCheckOutcome>();
        foreach (var environment in new[] { VerifyConfig.Dev, VerifyConfig.Prod })
        {
            if (config.CheckFor(environment) is null)
            {
                continue;
            }

            foreach (var task in tasks.List(includeClosed: true))
            {
                bool Has(string label) => task.Labels.Contains(label, StringComparer.OrdinalIgnoreCase);
                var verified = Has(VerifiedPrefix + environment) || (environment == VerifyConfig.Dev && Has(VerifiedPrefix + VerifyConfig.Prod));
                if (Has(DeployedPrefix + environment) && !verified && !Has(FailedPrefix + environment))
                {
                    outcomes.Add(await RunAsync(task.Number, environment, ct).ConfigureAwait(false));
                }
            }
        }

        return outcomes;
    }

    /// <summary>Runs the check of <paramref name="environment"/> for a task now ("Check again" and the tick both use this).</summary>
    public async Task<VerifyCheckOutcome> RunAsync(int number, string environment, CancellationToken ct)
    {
        environment = environment.Trim().ToLowerInvariant();
        var command = config.CheckFor(environment) ?? throw new InvalidOperationException($"verify.checkCommand has no command for \"{environment}\".");
        _ = tasks.Get(number) ?? throw new InvalidOperationException($"There is no task {number}.");
        var variables = new Dictionary<string, string?>
        {
            ["AUTOPILOT_TASK_ID"] = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["AUTOPILOT_MERGE_COMMIT"] = mergeCommitOf?.Invoke(number) ?? string.Empty,
            ["AUTOPILOT_ENVIRONMENT"] = environment,
        };
        var result = await ProcessRunner.RunAsync(ProgramPath.InFolder(command.Args[0], workingDirectory), command.Args.Skip(1), workingDirectory, TimeSpan.FromSeconds(command.TimeoutSeconds), variables, ct).ConfigureAwait(false);
        if (!result.TimedOut && result.ExitCode == 0)
        {
            string[] add = environment == VerifyConfig.Prod ? [VerifiedPrefix + VerifyConfig.Dev, VerifiedPrefix + VerifyConfig.Prod] : [VerifiedPrefix + environment];
            tasks.ChangeLabels(number, add, [FailedPrefix + environment]);
            var passed = $"Check {environment} passed (verify.checkCommand.{environment}).";
            tasks.AppendHistory(number, HistoryKind, passed);
            return new VerifyCheckOutcome(number, environment, true, $"Task {number}: {passed}");
        }

        var reason = result.TimedOut ? $"timed out after {command.TimeoutSeconds} s" : $"exit code {result.ExitCode}";
        var output = SecretRedactor.Redact(result.Output).Trim();
        var tail = output.Length > OutputTailChars ? output[^OutputTailChars..] : output;
        tasks.ChangeLabels(number, [FailedPrefix + environment], null);
        var failed = $"Check {environment} failed ({reason}).";
        tasks.AppendHistory(number, HistoryKind, failed, tail);
        return new VerifyCheckOutcome(number, environment, false, $"Task {number}: {failed}");
    }

    /// <summary>The end of the output the last failed check of <paramref name="environment"/> stored for a task, or null.</summary>
    public static string? FailureText(LocalTaskService tasks, int number, string environment)
    {
        var prefix = $"Check {environment} ";
        return tasks.Show(number)?.History
            .Where(h => h.Kind == HistoryKind && h.Summary.StartsWith(prefix, StringComparison.Ordinal))
            .OrderByDescending(h => h.Id).FirstOrDefault() is { } last && last.Summary.StartsWith(prefix + "failed", StringComparison.Ordinal)
            ? (string.IsNullOrWhiteSpace(last.Detail) ? last.Summary : last.Summary + "\n" + last.Detail) : null;
    }
}
