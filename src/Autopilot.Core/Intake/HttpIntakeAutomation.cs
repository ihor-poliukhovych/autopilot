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
    string? Error)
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
        return config.Intake.Http.IsComplete ? effective.WithTaskSource(SystemName) : effective;
    }

    public const string FromSourceLabel = "from-task-source";

    public static string ExternalId(string id) => $"{SystemName}:{id.Trim()}";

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
        var ready = await client.ListReadyAsync(ct).ConfigureAwait(false);
        var readyIds = ready.Select(t => t.Id.Trim()).ToHashSet(StringComparer.Ordinal);
        var imported = new List<int>();
        var problems = new List<string>();
        int already = 0, others = 0, waiting = 0;
        foreach (var task in ready.OrderBy(t => t.Number))
        {
            ct.ThrowIfCancellationRequested();
            var id = task.Id.Trim();
            if (id.Length == 0 || task.Number <= 0)
            {
                problems.Add("A task of the source has no id or no positive number and was left out.");
                continue;
            }

            var externalId = ExternalId(id);
            if (tasks.FindByExternalId(externalId) is not null)
            {
                already++;
                continue;
            }

            if (tasks.Get(task.Number) is not null)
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
                claim = await client.ClaimAsync(id, ct).ConfigureAwait(false);
            }
            catch (IntakeReadException ex)
            {
                problems.Add($"Task {id}: {ex.Message}");
                continue;
            }

            if (!claim.Won)
            {
                others++;
                continue;
            }

            try
            {
                imported.Add(tasks.Import(ToImport(task, externalId)).Task.Number);
            }
            catch (Exception ex) when (ex is Workspace.WorkspaceException or Microsoft.Data.Sqlite.SqliteException)
            {
                problems.Add($"Task {id} was claimed but not imported: {ex.Message}");
                await ReleaseQuietlyAsync(id, ct).ConfigureAwait(false);
            }
        }

        return new HttpIntakeReport(ready.Count, imported, already, others, waiting, problems, null);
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

    /// <summary>The task for a source task: its text, its acceptance tests, its link and its number.</summary>
    public static TaskImport ToImport(SourceTask task, string externalId)
    {
        var url = Uri.TryCreate(task.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && string.IsNullOrEmpty(uri.UserInfo) ? uri.ToString() : null;
        var body = new StringBuilder((task.Body ?? string.Empty).Trim());
        var acceptance = (task.Acceptance ?? []).Where(a => !string.IsNullOrWhiteSpace(a.Text)).OrderBy(a => a.Number).ToList();
        if (acceptance.Count > 0)
        {
            if (body.Length > 0)
            {
                body.Append("\n\n");
            }

            body.Append(AcceptanceTestsSection.Heading).Append('\n');
            foreach (var a in acceptance)
            {
                body.Append("- ").Append(a.Text.ReplaceLineEndings(" ").Trim()).Append('\n');
            }
        }

        var labels = new List<string> { FromSourceLabel };
        labels.AddRange((task.Labels ?? []).Where(l => !string.IsNullOrWhiteSpace(l)));
        var title = task.Title.ReplaceLineEndings(" ").Trim();
        return new TaskImport(externalId, title.Length == 0 ? "(untitled task)" : title, body.ToString().TrimEnd(), labels, false, url, task.Number);
    }
}
