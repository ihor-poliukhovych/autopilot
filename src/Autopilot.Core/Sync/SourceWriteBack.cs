using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Intake;

namespace Autopilot.Core.Sync;

/// <summary>
/// The GitHub side of <c>sync.writeBack</c> (ADR 0110, section 3): a comment and a close on the issue named by a
/// <c>github:owner/repo#N</c> external id, through the <c>gh</c> CLI the person is signed in with. It writes only to the repository
/// of <c>intake.github.repository</c>. A closed issue gets no write. The comment carries the <c>ref:event:&lt;key&gt;</c> line, so a
/// retry after a failed close does not comment twice.
/// </summary>
public sealed class GitHubWriteBackConnector(Func<GithubIntakeConfig> config, IGitHubIssueCloser gh) : ITrackerWriteBackConnector
{
    public const int ReferenceLength = 16;

    public string Name => "github";

    public bool CanClose => true;

    public async Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        var configured = config().Repository?.Trim() ?? string.Empty;
        if (!TryParse(action.ExternalId, out var repository, out var number))
        {
            throw new GitHubWriteException($"The external id \"{action.ExternalId}\" is not a GitHub issue (github:owner/name#number).");
        }

        if (!GithubIntakeConfig.IsRepository(configured) || !configured.Equals(repository, StringComparison.OrdinalIgnoreCase))
        {
            throw new GitHubWriteException($"{repository} is not the repository of intake.github.repository; nothing is written to it.");
        }

        if (await gh.IsClosedAsync(repository, number, ct).ConfigureAwait(false))
        {
            return [$"issue #{number.ToString(CultureInfo.InvariantCulture)} is closed already; nothing written"];
        }

        var said = new List<string>();
        if (action.Comment is { Length: > 0 } comment)
        {
            var marker = "ref:event:" + (action.Key.Length <= ReferenceLength ? action.Key : action.Key[..ReferenceLength]);
            if (await gh.HasCommentAsync(repository, number, marker, ct).ConfigureAwait(false))
            {
                said.Add("comment is there already");
            }
            else
            {
                await gh.CommentAsync(repository, number, comment + "\n\n" + marker, ct).ConfigureAwait(false);
                said.Add("comment added");
            }
        }

        if (action.Tag is { Length: > 0 } || action.State is { Length: > 0 })
        {
            said.Add("tag and state are not written to GitHub issues");
        }

        if (action.Close is { Length: > 0 } reason)
        {
            await gh.CloseAsync(repository, number, reason, ct).ConfigureAwait(false);
            said.Add($"issue closed ({reason})");
        }

        return said;
    }

    public static bool TryParse(string? externalId, out string repository, out int number)
    {
        repository = string.Empty;
        number = 0;
        const string prefix = "github:";
        if (externalId is null || !externalId.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var hash = externalId.LastIndexOf('#');
        if (hash <= prefix.Length)
        {
            return false;
        }

        repository = externalId[prefix.Length..hash];
        return GithubIntakeConfig.IsRepository(repository)
            && int.TryParse(externalId[(hash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;
    }
}

/// <summary>Sends each write to the connector of the task's source: <c>github:</c> to GitHub, an Azure DevOps work item to Azure DevOps (ADR 0110, section 3).</summary>
public sealed class SourceRoutedWriteBackConnector(Func<ITrackerWriteBackConnector?> gitHub, Func<ITrackerWriteBackConnector?> azureDevOps, Func<ITrackerWriteBackConnector?>? taskSource = null) : ITrackerWriteBackConnector
{
    public string Name => "tracker";

    public bool CanClose => true;

    public async Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        var source = TaskEventNames.Sources.Of(action.ExternalId);
        var target = source switch
        {
            TaskEventNames.Sources.GitHub => gitHub(),
            TaskEventNames.Sources.AzureDevOps => azureDevOps(),
            HttpIntakeAutomation.SystemName => taskSource?.Invoke(),
            _ => null,
        };
        if (target is null)
        {
            throw new InvalidOperationException(TrackerWriteBackService.NoConnector + $" (source: {source})");
        }

        var said = await target.ApplyAsync(action, ct).ConfigureAwait(false);
        return [.. said.Select(line => target.Name + ": " + line)];
    }
}

/// <summary>What one run of the write-back automation did.</summary>
public sealed record SourceWriteBackReport(bool Succeeded, string Text);

/// <summary>
/// The built-in <c>source-writeback</c> automation (ADR 0110): on each run it reads the events of the last days from the event log,
/// stores the write of every event a rule of <c>sync.writeBack.events</c> wants, and applies what is pending. No agent run. The
/// seven events of the pool (queued, started, ...) are written back by the pool itself and are not read here.
/// </summary>
public sealed class SourceWriteBackAutomation(TaskEventLog log, TrackerWriteBackService service, Func<SyncWriteBackConfig> config, TimeProvider? clock = null)
{
    /// <summary>How far back the event log is read. A write is stored once per event, so a longer look only matters after a long stop.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<SourceWriteBackReport> RunAsync(CancellationToken ct)
    {
        var settings = config();
        if (!settings.Enabled)
        {
            return new SourceWriteBackReport(true, "Write-back to the source is off for this project. Nothing was written.");
        }

        var queued = 0;
        var previewed = 0;
        var refused = 0;
        var skipped = new List<string>();
        foreach (var evt in log.Since(_clock.GetUtcNow() - Window).Where(e => !SyncEvents.All.Contains(e.Event, StringComparer.OrdinalIgnoreCase)))
        {
            var result = service.EnqueueEvent(evt);
            switch (result.Stage)
            {
                case WriteBackStage.Queued: queued++; break;
                case WriteBackStage.Previewed: previewed++; break;
                case WriteBackStage.Refused: refused++; break;
                case WriteBackStage.Skipped: skipped.Add($"#{result.TaskNumber} {result.Event} skipped: {result.Detail}"); break;
            }
        }

        var written = await service.FlushAsync(ct).ConfigureAwait(false);
        var lines = new List<string>();
        var mode = settings.Preview ? "preview" : "on";
        lines.Add(queued + previewed + refused + skipped.Count + written + service.LastFailures.Count == 0
            ? $"Write-back ({mode}): nothing new."
            : $"Write-back ({mode}): {written} written, {previewed} previewed, {queued} stored, {skipped.Count} skipped, {service.LastFailures.Count} failed.");
        lines.AddRange(skipped);
        lines.AddRange(service.LastFailures.Select(f => "Failed: " + f));
        if (refused > 0)
        {
            lines.Add($"{refused} comment(s) not sent: they hold a secret-looking string.");
        }

        return new SourceWriteBackReport(service.LastFailures.Count == 0, string.Join(Environment.NewLine, lines));
    }
}
