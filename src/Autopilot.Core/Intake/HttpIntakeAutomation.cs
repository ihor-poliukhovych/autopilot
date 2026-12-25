using System.Globalization;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>What one run of the HTTP intake did. <see cref="Error"/> is set when the source could not be read.</summary>
public sealed record HttpIntakeReport(
    int Offered,
    IReadOnlyList<int> Imported,
    int AlreadyImported,
    int ClaimedByOthers,
    int WaitingOnDependencies,
    IReadOnlyList<string> Problems,
    string? Error,
    IReadOnlyList<int>? Reopened = null)
{
    public bool Succeeded => Error is null;

    /// <summary>One sentence for the Settings page and the CLI. A claim another runner won is not mentioned as a problem.</summary>
    public string Summary
    {
        get
        {
            if (Error is not null)
            {
                return "Could not check: " + Error;
            }

            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"{Offered} ready in the source, {Imported.Count} taken");
            if (Imported.Count > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $" ({string.Join(", ", Imported.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)))})");
            }

            if (Reopened is { Count: > 0 })
            {
                text.Append(CultureInfo.InvariantCulture, $", {Reopened.Count} taken back");
            }

            text.Append(CultureInfo.InvariantCulture, $", {AlreadyImported} already here, {ClaimedByOthers} held by another runner, {WaitingOnDependencies} waiting for dependencies.");
            foreach (var problem in Problems)
            {
                text.Append(' ').Append(problem);
            }

            return text.ToString();
        }
    }
}

/// <summary>
/// The built-in HTTP intake (ADR 0261): lists the ready tasks of the task source, claims each one and imports it only when
/// the claim answered 200. A 409 means another runner holds the task: nothing is imported and nothing is reported as an
/// error. A task whose dependencies are not done is not claimed. With <c>intake.http.enabled</c> false no call is made.
/// </summary>
public sealed class HttpIntakeAutomation(LocalTaskService tasks, HttpTaskSourceClient client, TimeProvider? clock = null)
{
    /// <summary>The system part of the external id <c>&lt;system&gt;:&lt;id&gt;</c>.</summary>
    public const string SystemName = "tasksource";

    /// <summary>The write-back settings in effect: <c>sync.writeBack</c>, the legacy <c>intake.github.closeOnMerge</c> rule (ADR 0110, section 6) and, with a complete <c>intake.http</c>, the built-in task-source rules (ADR 0261).</summary>
    public static SyncWriteBackConfig EffectiveWriteBack(AutopilotConfig config)
    {
        var effective = config.Sync.WriteBack.WithCloseOnMerge(config.Intake.Github.CloseOnMerge);
        return config.Intake.Http.IsComplete ? effective.WithTaskSource(SystemName) : effective; // Other sources keep their own settings.
    }

    public const string FromSourceLabel = "from-task-source";

    public static string ExternalId(string id) => $"{SystemName}:{id.Trim()}";

    /// <summary>What to tell a person after tasks were taken in with no pool run to renew their claims; null when none was.</summary>
    public static string? LeaseNote(HttpIntakeConfig config, HttpIntakeReport report)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(report);
        return report.Imported.Count + (report.Reopened?.Count ?? 0) == 0
            ? null
            : string.Create(CultureInfo.InvariantCulture, $"Their claims last {config.LeaseSeconds / 60.0:0.#} minutes and are renewed while a pool runs.");
    }

    /// <summary>The project's <c>intake.http</c> settings, or the defaults (off) when the section is missing.</summary>
    public static HttpIntakeConfig ConfigOf(IntakeConfig? intake) => intake?.Http ?? new HttpIntakeConfig();

    /// <summary>
    /// Queues the imported tasks when <c>intake.http.autoQueue</c> is <c>agent-ready</c> and the project's <c>autoQueue.enabled</c> is on
    /// (ADR 0116). An imported task has had no triage yet, so <c>autoQueue.maxRisk</c> is applied by the pool's own triage, not here.
    /// Returns the note saying why a task was not queued, or null.
    /// </summary>
    public static string? QueueImported(HttpIntakeConfig http, AutoQueueConfig guard, IReadOnlyList<int> imported, Func<string, string?> queue)
    {
        if (imported.Count == 0 || !string.Equals(http.EffectiveAutoQueue, IntakeAutoQueue.AgentReady, StringComparison.Ordinal))
        {
            return null;
        }

        if (!guard.Enabled)
        {
            var names = string.Join(", ", imported.Select(n => "#" + n.ToString(CultureInfo.InvariantCulture)));
            return $"autoQueue.enabled is false, so agent-ready queues nothing ({names} wait). Switch autoQueue.enabled on to queue them.";
        }

        var notes = new List<string>();
        foreach (var number in imported)
        {
            var id = number.ToString(CultureInfo.InvariantCulture);
            if (queue(id) is { } why)
            {
                notes.Add($"#{id} {why}");
            }
        }

        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    /// <summary>True when the intake is on and one interval (<c>intake.http.intervalSeconds</c>) has passed since the last check.</summary>
    public static bool IsDue(HttpIntakeConfig config, DateTimeOffset? lastCheck, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Enabled && (lastCheck is null || now - lastCheck.Value >= TimeSpan.FromSeconds(config.IntervalSeconds));
    }

    public Task<HttpIntakeReport> RunAsync(IntakeConfig? intake, CancellationToken ct) => RunAsync(ConfigOf(intake), ct);

    public async Task<HttpIntakeReport> RunAsync(HttpIntakeConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!config.Enabled)
        {
            return new HttpIntakeReport(0, [], 0, 0, 0, [], null);
        }

        var now = (clock ?? TimeProvider.System).GetUtcNow();
        HttpIntakeReport report;
        try
        {
            report = await ImportAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or System.Text.Json.JsonException
            or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            report = new HttpIntakeReport(0, [], 0, 0, 0, [], ex is System.Text.Json.JsonException ? "The task source gave an answer that could not be read." : ex.Message);
        }

        tasks.MarkIntake(now, report.Summary);
        return report;
    }

    private async Task<HttpIntakeReport> ImportAsync(CancellationToken ct)
    {
        var problems = new List<string>();
        client.Skipped = problems.Add;
        var ready = await client.ListReadyAsync(ct).ConfigureAwait(false);
        var readyIds = ready.Select(t => t.Id.Trim()).ToHashSet(StringComparer.Ordinal);
        var imported = new List<int>();
        var reopened = new List<int>();
        var claims = SourceClaimStore.For(tasks.Workspace, tasks.ProjectKey);
        claims.All(); // A claim file that cannot be read stops here, before anything is claimed.
        int already = 0, others = 0, waiting = 0;
        foreach (var task in ready.OrderBy(t => t.Number))
        {
            ct.ThrowIfCancellationRequested();
            var id = task.Id.Trim();
            var externalId = ExternalId(id);
            // A task the claim keeper closed is opened again when this machine wins it again.
            var closed = tasks.FindByExternalId(externalId);
            if (closed is not null && !(closed.Closed && claims.Get(id).Lost))
            {
                already++;
                continue;
            }

            if (closed is null && task.Number is <= 0 or > HttpTaskSourceClient.MaxTaskNumber)
            {
                problems.Add($"Task {id} has no positive number that can be used; it was not claimed.");
                continue;
            }

            if (closed is null && tasks.Get(task.Number) is not null)
            {
                problems.Add($"Task {id} has the number {task.Number}, which another task of this project uses; it was not claimed.");
                continue;
            }

            if (NotDone(task, readyIds))
            {
                waiting++;
                continue;
            }

            ClaimResult claim;
            try
            {
                claim = await claims.ClaimAsync(client, id, clock ?? TimeProvider.System, ct).ConfigureAwait(false);
            }
            catch (IntakeReadException ex) when (ex is not SourceClaimsUnreadableException)
            {
                problems.Add($"Task {id}: {ex.Message}");
                if (ex is LeaseNotConfirmedException)
                {
                    await ReleaseQuietlyAsync(id, ct).ConfigureAwait(false);
                }

                continue;
            }

            if (!claim.Won)
            {
                others++;
                continue;
            }

            try
            {
                if (closed is null)
                {
                    var item = ToImport(task, externalId);
                    var made = tasks.Import(item).Task;
                    imported.Add(made.Number);
                    SourceText.Remember(claims, id, item with { Title = made.Title, Body = made.Body });
                }
                else
                {
                    Reopen(closed, ToImport(task, externalId), claims, id);
                    reopened.Add(closed.Number);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not SourceClaimsUnreadableException)
            {
                // Whatever this one item did, the claim goes back and the others are still taken.
                problems.Add($"Task {id} was claimed but not imported: {ex.Message}");
                await ReleaseQuietlyAsync(id, ct).ConfigureAwait(false);
            }
        }

        return new HttpIntakeReport(ready.Count, imported, already, others, waiting, problems, null, reopened);
    }

    private void Reopen(LocalTask closed, TaskImport item, SourceClaimStore claims, string id)
    {
        var queued = claims.Get(id).Queued;
        SourceText.Apply(tasks, claims, id, closed, item);
        tasks.Reopen(closed.Number, "autopilot");

        // Closing took the task off the parked list, so an entry there now is from the run the lost claim stopped.
        queued |= new Pool.PoolStateStore(tasks.Workspace, tasks.ProjectKey).Unpark(closed.Number.ToString(CultureInfo.InvariantCulture));
        tasks.AppendHistory(closed.Number, LocalTaskService.HistoryKind.Reopened, "This machine holds the claim again.", null);
        claims.Update(id, s => s with { Lost = false, Queued = false });
        if (queued)
        {
            new Pool.PoolService(tasks.Workspace, tasks.ProjectKey).Add(closed.Number.ToString(CultureInfo.InvariantCulture));
        }
    }

    // A dependency is not done while it is in the same ready list or while its local copy is open. The source decides what
    // it offers; this is the second guard (ADR 0261).
    private bool NotDone(SourceTask task, HashSet<string> readyIds) =>
        (task.DependsOn ?? []).Any(dep => readyIds.Contains(dep.Trim()) || tasks.FindByExternalId(ExternalId(dep)) is { Closed: false });

    private async Task ReleaseQuietlyAsync(string id, CancellationToken ct)
    {
        try
        {
            await client.ReleaseAsync(id, "The task could not be imported.", ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException)
        {
            // The lease ends by itself.
        }
    }

    /// <summary>The only labels taken from the source: they say the kind of work and relax nothing.</summary>
    public static IReadOnlyList<string> SourceLabels { get; } = [GitHubIntakeService.BugLabel, GitHubIntakeService.IdeaLabel];

    public const int MaxAcceptanceTests = 50;
    public const int MaxAcceptanceLength = 500;

    /// <summary>
    /// The task for a source task: its text, its acceptance tests, its link and its number. The text is data, as a tracker's:
    /// hidden and invisible parts are dropped, the length is capped and the body is quoted, so no line of it is a task field or a
    /// person's answer. Of the labels only <see cref="SourceLabels"/> are taken.
    /// </summary>
    public static TaskImport ToImport(SourceTask task, string externalId)
    {
        var url = Uri.TryCreate(task.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) ? uri.ToString() : null;
        var body = new StringBuilder(IssueText.Body(task.Body));
        var acceptance = (task.Acceptance ?? []).OrderBy(a => a.Number)
            .Select(a => IssueText.Visible(IssueText.StripHidden(a.Text ?? string.Empty)).ReplaceLineEndings(" ").Trim())
            .Where(a => a.Length > 0).Take(MaxAcceptanceTests)
            .Select(a => a.Length <= MaxAcceptanceLength ? a : a[..MaxAcceptanceLength]).ToList();
        if (acceptance.Count > 0)
        {
            if (body.Length > 0)
            {
                body.Append("\n\n");
            }

            body.Append(AcceptanceTestsSection.Heading).Append('\n');
            foreach (var a in acceptance)
            {
                body.Append("- ").Append(a).Append('\n');
            }
        }

        var labels = new List<string> { FromSourceLabel };
        labels.AddRange(SourceLabels.Where(known => (task.Labels ?? []).Any(l => string.Equals(l?.Trim(), known, StringComparison.OrdinalIgnoreCase))));
        var title = string.IsNullOrWhiteSpace(task.Title) ? "(untitled task)" : IssueText.Title(task.Title);
        return new TaskImport(externalId, title, body.ToString().TrimEnd(), labels, false, url, task.Number);
    }
}
