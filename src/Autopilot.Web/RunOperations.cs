using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;


public sealed record RunOverview(
    IReadOnlyList<RunRecord> Runs,
    RunStatsView Stats,
    IReadOnlyList<JobView> Jobs,
    RunStatus Status);

public sealed record RunStatsView(int TotalRuns, int GatePassed, int GateRejected, int Decided, int Agreed, int GateTooLenient, int GateTooStrict, double? AgreementRate, int Regressions = 0, int AgreedWithChanges = 0, int Derived = 0);

public sealed record JobView(JobRecord Job, string? LogTail, bool DraftPr = true);

public sealed record RunDetail(RunRecord Run, JsonElement? Gate, string? Report, string? Diff, bool DiffTruncated, string? GateLog, string? Base = null, string? TargetWarning = null);

/// <summary>Run history, one run's gate report and diff, jobs and the Stop button.</summary>
public sealed class RunOperations(WebUiOptions options)
{
    public const int MaxDiffChars = 400_000;
    public const int LogLines = 60;

    public async Task<RunOverview> OverviewAsync(ProjectScope scope, CancellationToken ct)
    {
        var s = scope.Runs.Stats();
        var jobs = new List<JobView>();
        foreach (var job in scope.Jobs.List().Take(15))
        {
            jobs.Add(new JobView(job, job.IsActive ? await TailAsync(scope, job.Id, ct).ConfigureAwait(false) : null));
        }

        return new RunOverview(
            scope.Runs.List(null, 100),
            new RunStatsView(s.TotalRuns, s.GatePassed, s.GateRejected, s.Decided, s.Agreed, s.GateTooLenient, s.GateTooStrict, s.AgreementRate, s.Regressions, s.AgreedWithChanges, s.Derived),
            jobs,
            TaskOperations.Status(scope));
    }

    public async Task<JobView> JobAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        var job = scope.Jobs.Get(id) ?? throw new NotFoundException($"There is no job \"{id}\".");
        return new JobView(job, await TailAsync(scope, id, ct).ConfigureAwait(false), scope.Settings.Read().Config.Publisher.Draft);
    }

    /// <summary>Stops this one job and the processes it started. Other jobs and the pool run are not touched.</summary>
    public bool Stop(ProjectScope scope, string id)
    {
        _ = scope.Jobs.Get(id) ?? throw new NotFoundException($"There is no job \"{id}\".");
        return scope.Jobs.Cancel(id, options.Killer, scope.Lock);
    }

    public async Task<RunDetail> DetailAsync(ProjectScope scope, long id, CancellationToken ct)
    {
        var run = scope.Runs.Get(id) ?? throw new NotFoundException($"There is no run {id}.");
        if (!ProjectPaths.IsValidId(run.WorkItemId))
        {
            return new RunDetail(run, null, null, null, false, null);
        }

        var folder = ProjectPaths.RunFolder(scope.Project.RepositoryFolder, run.WorkItemId, scope.DataFolder);
        JsonElement? gate = null;
        if (await ReadAsync(Path.Combine(folder, GateReport.FileName), ct).ConfigureAwait(false) is { } json)
        {
            try
            {
                gate = JsonDocument.Parse(json).RootElement.Clone();
            }
            catch (JsonException)
            {
                gate = null;
            }
        }

        var report = await ReadAsync(Path.Combine(folder, "PULL_REQUEST.md"), ct).ConfigureAwait(false)
            ?? await ReadAsync(Path.Combine(folder, "REJECTED.md"), ct).ConfigureAwait(false);
        var diff = await ReadAsync(Path.Combine(folder, "change.patch"), ct).ConfigureAwait(false);
        var truncated = diff is not null && diff.Length > MaxDiffChars;
        var gateLog = await ReadAsync(Path.Combine(folder, "gate-log.txt"), ct).ConfigureAwait(false);
        var baseText = (await ReadAsync(Path.Combine(folder, Autopilot.Core.Pipeline.AutopilotPipeline.BaseFileName), ct).ConfigureAwait(false))?.Trim();
        // A run whose base is not the branch of the task's own release is flagged; the tool changes nothing.
        var catalog = ReleaseCatalog.For(ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Releases, scope.Project.RepositoryFolder, scope.Options.RemoteBranches);
        string? warning = null;
        if (catalog.Any && baseText is { Length: > 0 })
        {
            var task = (await scope.CreateList().ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(e => e.Id == run.WorkItemId);
            warning = catalog.TargetWarning(task?.Release, baseText);
        }

        return new RunDetail(run, gate, report, truncated ? diff![..MaxDiffChars] : diff, truncated, gateLog is { Length: > 20_000 } ? gateLog[^20_000..] : gateLog, baseText is { Length: > 0 } ? baseText : null, warning);
    }

    /// <summary>
    /// The raw diff of a run's task branch for the System diff tab: the whole branch against its base, or what one step
    /// committed (see <see cref="Autopilot.Core.Diff.DiffScopes"/>). Read from the repository, so it works without an explainer page.
    /// </summary>
    public async Task<Autopilot.Core.Diff.ScopedDiff> ScopedDiffAsync(ProjectScope scope, long id, string? diffScope, CancellationToken ct)
    {
        var (git, folder, baseCommit, branch) = await DiffSourceAsync(scope, id, ct).ConfigureAwait(false);
        return await Autopilot.Core.Diff.DiffScopes.ReadAsync(git, folder, baseCommit, branch, diffScope, MaxDiffChars, ct).ConfigureAwait(false);
    }

    /// <summary>One file of a scope with its parsed lines: what a very big change loads when a file is opened. Refuses a path that is not in the scope, and (409) a <paramref name="head"/> the branch has moved on from.</summary>
    public async Task<Autopilot.Core.Diff.DiffFileView> DiffFileAsync(ProjectScope scope, long id, string? diffScope, string? path, int occurrence, string? head, CancellationToken ct)
    {
        var clean = CheckedPath(path);
        var (git, folder, baseCommit, branch) = await DiffSourceAsync(scope, id, ct).ConfigureAwait(false);
        return await SameHeadAsync(Autopilot.Core.Diff.DiffScopes.ReadFileAsync(git, folder, baseCommit, branch, diffScope, clean, occurrence, head, ct)).ConfigureAwait(false)
            ?? throw new NotFoundException($"{clean} is not a file of this change.");
    }

    /// <summary>Unchanged lines of a file of the change from the head commit of the run's branch: at most 500 per answer. Refuses a path that is not in the change, and (409) a <paramref name="head"/> the branch has moved on from.</summary>
    public async Task<Autopilot.Core.Diff.ContextLines> DiffContextAsync(ProjectScope scope, long id, string? path, int from, int to, string? head, CancellationToken ct)
    {
        var clean = CheckedPath(path);
        var (git, _, baseCommit, branch) = await DiffSourceAsync(scope, id, ct).ConfigureAwait(false);
        return await SameHeadAsync(Autopilot.Core.Diff.DiffScopes.ReadContextAsync(git, baseCommit, branch, clean, from, to, head, ct)).ConfigureAwait(false)
            ?? throw new NotFoundException($"{clean} is not a file of this change.");
    }

    private static async Task<T> SameHeadAsync<T>(Task<T> read)
    {
        try
        {
            return await read.ConfigureAwait(false);
        }
        catch (Autopilot.Core.Diff.DiffHeadMovedException ex)
        {
            throw new ConflictException(ex.Message);
        }
    }

    // A path of the diff is relative and stays inside the repository. Whether it is a file of the change is checked against the diff itself.
    private static string CheckedPath(string? path)
    {
        var normal = (path ?? string.Empty).Replace('\\', '/');
        var hasDrive = normal.Length > 1 && char.IsAsciiLetter(normal[0]) && normal[1] == ':'; // a colon elsewhere is a legal file name in git
        if (normal.Length == 0 || normal.StartsWith('/') || hasDrive || normal.Split('/').Contains(".."))
        {
            throw new ArgumentException("The path must be a file of the change, relative to the repository.");
        }

        return path!;
    }

    private static async Task<(Autopilot.Core.Git.GitClient Git, string Folder, string BaseCommit, string Branch)> DiffSourceAsync(ProjectScope scope, long id, CancellationToken ct)
    {
        var run = scope.Runs.Get(id) ?? throw new NotFoundException($"There is no run {id}.");
        if (!ProjectPaths.IsValidId(run.WorkItemId) || string.IsNullOrEmpty(run.Branch))
        {
            throw new NotFoundException($"Run {id} has no branch to show.");
        }

        var folder = ProjectPaths.RunFolder(scope.Project.RepositoryFolder, run.WorkItemId, scope.DataFolder);
        var baseCommit = await ReadBaseCommitAsync(scope, run, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(baseCommit))
        {
            throw new NotFoundException($"Run {id} has no base commit to compare with.");
        }

        return (new Autopilot.Core.Git.GitClient(scope.Project.RepositoryFolder), folder, baseCommit, run.Branch);
    }

    /// <summary>The base commit of a run: the last word of its base file, or null when that is not a full commit id.</summary>
    public static async Task<string?> ReadBaseCommitAsync(ProjectScope scope, RunRecord run, CancellationToken ct)
    {
        if (!ProjectPaths.IsValidId(run.WorkItemId))
        {
            return null;
        }

        var folder = ProjectPaths.RunFolder(scope.Project.RepositoryFolder, run.WorkItemId, scope.DataFolder);
        var baseText = (await ReadAsync(Path.Combine(folder, Autopilot.Core.Pipeline.AutopilotPipeline.BaseFileName), ct).ConfigureAwait(false))?.Trim();
        var baseCommit = baseText?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return baseCommit is { Length: 40 or 64 } && baseCommit.All(char.IsAsciiHexDigit) ? baseCommit : null;
    }

    public bool Decide(ProjectScope scope, long id, string decision) =>
        Enum.TryParse<HumanDecision>(decision, ignoreCase: true, out var parsed)
            ? scope.Runs.RecordDecision(id, parsed)
            : throw new ArgumentException("The decision must be \"merged\" or \"rejected\".");

    private static async Task<string?> TailAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        try
        {
            return await scope.Jobs.ReadLogAsync(id, LogLines, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadAsync(string path, CancellationToken ct) =>
        File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null;
}
