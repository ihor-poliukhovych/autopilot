using Autopilot.Core.Process;
using Autopilot.Core.Updates;

namespace Autopilot.Core.Scheduling;

/// <summary>A scheduler that can say what command a job runs. Both real schedulers can; a test fake may.</summary>
public interface IJobCommandReader
{
    /// <summary>The full command line of the job, or null when there is no such job or it cannot be read.</summary>
    Task<string?> CommandOfAsync(string jobName, CancellationToken ct);
}

/// <summary>What the scheduler says about a job besides its command: the folder it starts in and the result of its last start (ADR 0219).</summary>
public sealed record JobHealth(string? WorkingDirectory, int? LastResult);

/// <summary>A scheduler that can say how a job is set up and how its last start ended. Windows can; cron cannot.</summary>
public interface IJobHealthReader
{
    /// <summary>Null when there is no such job or the scheduler cannot tell.</summary>
    Task<JobHealth?> HealthOfAsync(string jobName, CancellationToken ct);
}

/// <summary>The problems <c>doctor</c> names for a job (ADR 0219). A job is fine when this returns nothing.</summary>
public static class JobHealthRules
{
    // Task Scheduler's own states in "Last Result": 0 success, 0x41300 ready, 0x41301 running, 0x41303 not run yet, 0x41306 stopped by a person.
    private static readonly HashSet<int> NotAnError = [0, 0x41300, 0x41301, 0x41303, 0x41306];

    public static IReadOnlyList<string> Problems(JobHealth health, bool hasRecordedRun)
    {
        ArgumentNullException.ThrowIfNull(health);
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(health.WorkingDirectory))
        {
            problems.Add("it has no working directory");
        }

        if (health.LastResult is { } code && !NotAnError.Contains(code) && !hasRecordedRun)
        {
            problems.Add($"its last start ended with error code 0x{code:X8} ({code}) and no run was recorded");
        }

        return problems;
    }
}

public enum ScheduledProgramState
{
    /// <summary>Runs the same version as the install it is compared with, or a newer one.</summary>
    Current,

    /// <summary>An older version, or the same number built from another commit.</summary>
    Older,

    /// <summary>The file the job starts is not there.</summary>
    Missing,

    /// <summary>The file is there but did not answer <c>--version</c> in time.</summary>
    NotRunnable,
}

public sealed record ScheduledProgramFinding(string JobName, string Executable, ScheduledProgramState State, string? Version, string Detail)
{
    public bool IsProblem => State != ScheduledProgramState.Current;
}

/// <summary>
/// Task 697: finds scheduled jobs that start an Autopilot other than the one a person just installed. A job keeps the path it had when
/// it was turned on; a separate copy of the program stays on its old build after <c>autopilot update</c>, and from then on the job fails
/// ("this Autopilot is older than the workspace database") without a trace.
/// </summary>
public sealed class ScheduledProgramInspector(
    IJobCommandReader reader,
    Func<string, CancellationToken, Task<ProcessResult>> runVersion,
    Func<string, bool>? exists = null)
{
    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<string, bool> _exists = exists ?? File.Exists;

    /// <summary>The program (first word) of a command line, with or without quotes around it.</summary>
    public static string? ExecutableOf(string? command)
    {
        var text = (command ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        if (text[0] == '"')
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var space = text.IndexOfAny([' ', '\t']);
        return space < 0 ? text : text[..space];
    }

    /// <summary>The first line of the <c>--version</c> output as a version, or null when it holds none.</summary>
    public static AppVersion? VersionOf(ProcessResult result)
    {
        if (!result.Succeeded)
        {
            return null;
        }

        var line = result.StandardOutput.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (line is null || !char.IsAsciiDigit(line[0]))
        {
            return null;
        }

        return AppVersion.Parse(line.Split(' ', 2)[0]);
    }

    /// <summary>True when <paramref name="job"/> is older than <paramref name="reference"/>: a lower number, or the same number from another commit.</summary>
    public static bool IsOlder(AppVersion job, AppVersion reference)
    {
        if (Version.TryParse(job.BaseNumber, out var a) && Version.TryParse(reference.BaseNumber, out var b) && a != b)
        {
            return a < b;
        }

        var jobPre = job.Number.Contains('-', StringComparison.Ordinal);
        var refPre = reference.Number.Contains('-', StringComparison.Ordinal);
        if (jobPre != refPre)
        {
            return jobPre;
        }

        if (!string.Equals(job.Number, reference.Number, StringComparison.Ordinal))
        {
            return string.CompareOrdinal(job.Number, reference.Number) < 0;
        }

        return job.Commit is not null && reference.Commit is not null && !string.Equals(job.Commit, reference.Commit, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Looks at each job that exists. A job that starts <paramref name="skip"/> (the install itself, by path) is not looked at.
    /// The same file is asked for its version once.
    /// </summary>
    public async Task<IReadOnlyList<ScheduledProgramFinding>> InspectAsync(IEnumerable<string> jobNames, AppVersion reference, Func<string, bool>? skip, CancellationToken ct)
    {
        var answers = new Dictionary<string, (ScheduledProgramState State, AppVersion? Version, string Detail)>(StringComparer.OrdinalIgnoreCase);
        var findings = new List<ScheduledProgramFinding>();
        foreach (var name in jobNames.Distinct(StringComparer.Ordinal))
        {
            var command = await reader.CommandOfAsync(name, ct).ConfigureAwait(false);
            if (ExecutableOf(command) is not { } exe || exe.Contains('\uFFFD', StringComparison.Ordinal))
            {
                continue; // no such job, or a path that was garbled on the way: say nothing rather than guess
            }

            if (skip is not null && skip(exe))
            {
                continue;
            }

            if (!answers.TryGetValue(exe, out var answer))
            {
                answer = await AskAsync(exe, reference, ct).ConfigureAwait(false);
                answers[exe] = answer;
            }

            findings.Add(new ScheduledProgramFinding(name, exe, answer.State, answer.Version?.Display, answer.Detail));
        }

        return findings;
    }

    private async Task<(ScheduledProgramState, AppVersion?, string)> AskAsync(string exe, AppVersion reference, CancellationToken ct)
    {
        if (Path.IsPathRooted(exe) && !_exists(exe))
        {
            return (ScheduledProgramState.Missing, null, "the file is not there");
        }

        ProcessResult result;
        try
        {
            result = await runVersion(exe, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (ScheduledProgramState.NotRunnable, null, "it cannot be started: " + ex.Message);
        }

        if (VersionOf(result) is not { } version)
        {
            return (ScheduledProgramState.NotRunnable, null, result.TimedOut ? "it did not answer --version in time" : "it did not answer --version with a version");
        }

        return IsOlder(version, reference)
            ? (ScheduledProgramState.Older, version, $"version {version.Display}, this install is {reference.Display}")
            : (ScheduledProgramState.Current, version, $"version {version.Display}");
    }

    /// <summary>The real way to ask for a version: start the file with <c>--version</c> and wait a few seconds.</summary>
    public static Task<ProcessResult> RunVersionAsync(string exe, CancellationToken ct) =>
        ProcessRunner.RunAsync(exe, ["--version"], Environment.CurrentDirectory, VersionTimeout, null, ct);

    /// <summary>The job names a project's schedules use, as far as the workspace stores them.</summary>
    public static IEnumerable<string> JobNamesOf(string projectKey, bool hasNightPlan, IEnumerable<PromptSchedule> prompts)
    {
        if (hasNightPlan)
        {
            yield return ScheduleService.JobName(projectKey);
            yield return ScheduleService.CatchUpJobName(projectKey);
            yield return ScheduleService.KeeperJobName(projectKey);
            yield return ScheduleService.ResumeJobName(projectKey);
        }

        foreach (var schedule in prompts.Where(s => s.Enabled && !s.IsEvent))
        {
            yield return PromptScheduleJobs.JobName(projectKey, schedule.Id);
        }
    }

    /// <summary>What a person does about a finding. <paramref name="runningFolder"/> is where the updated program lives.</summary>
    public static string FixFor(ScheduledProgramFinding finding, string projectKey, string? scheduleId, string runningFolder)
    {
        var rewrite = scheduleId is not null
            ? $"Run 'autopilot schedule on {scheduleId} --project {projectKey}' from the updated install to write its path into the job"
            : $"Run 'autopilot schedule set --project {projectKey} --at <time> --yes' from the updated install (the same options as before) to write its path into the jobs";
        var folder = Path.GetDirectoryName(finding.Executable);
        var refresh = string.IsNullOrEmpty(folder)
            ? string.Empty
            : OperatingSystem.IsWindows()
                ? $", or refresh the separate copy: robocopy \"{runningFolder}\" \"{folder}\" /E"
                : $", or refresh the separate copy: cp -R \"{runningFolder}/.\" \"{folder}/\"";
        return rewrite + (finding.State == ScheduledProgramState.Missing ? string.Empty : refresh) + ".";
    }

    /// <summary>The id of the prompt schedule behind a job name, or null for the night schedule's jobs.</summary>
    public static string? ScheduleIdOf(string jobName, string projectKey)
    {
        var prefix = $"Autopilot {projectKey} schedule ";
        return jobName.StartsWith(prefix, StringComparison.Ordinal) ? jobName[prefix.Length..] : null;
    }

    public static string Describe(ScheduledProgramFinding finding) =>
        $"scheduled job '{finding.JobName}' starts {finding.Executable}: {finding.Detail}";
}
