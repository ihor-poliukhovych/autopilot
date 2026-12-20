using Autopilot.Core.Updates;

namespace Autopilot.Core.SelfUpdate;

/// <summary>
/// The self-update host for a build that came from the package feed: the "newest commit" is the newest release on NuGet.org and
/// the "build" is <c>dotnet tool install --tool-path app-&lt;version&gt;</c> of that release, so the running folder is never touched.
/// Stopping and starting the pool and UI, health and schedules are those of the inner host. A release has passed the release
/// workflow, so there is no CI to ask. Its database migrations are not known before it runs, so the update assumes there is one
/// (no way back to the old build if the new one is not healthy).
/// </summary>
public sealed class FeedSelfUpdateHost(ISelfUpdateHost inner, PackageFeed feed, IUpdateRunner runner, string workingDirectory) : ISelfUpdateHost
{
    public int CurrentMigrationVersion => inner.CurrentMigrationVersion;

    public Task<string?> FetchRemoteHeadAsync(CancellationToken ct) => feed.LatestAsync(ct);

    public Task<CiState> CiStateAsync(string sha, CancellationToken ct) => Task.FromResult(CiState.Green);

    public Task<bool> VerifyLocallyAsync(string sha, Action<string> log, CancellationToken ct) => Task.FromResult(true);

    public Task<int> MigrationVersionAsync(string sha, CancellationToken ct) => Task.FromResult(int.MaxValue);

    public async Task<bool> PublishAsync(string sha, string folder, Action<string> log, CancellationToken ct)
    {
        var run = await runner.RunAsync("dotnet", ["tool", "install", "Autopilot", "--tool-path", folder, "--version", sha, "--add-source", PackageFeedOptions.SourceUrl], workingDirectory, ct).ConfigureAwait(false);
        foreach (var line in run.Output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            log(line.TrimEnd());
        }

        return run.ExitCode == 0;
    }

    public Task<PoolStop?> StopPoolsAsync(Action<string> log, CancellationToken ct) => inner.StopPoolsAsync(log, ct);

    public void ResumePools(PoolStop stop, Action<string> log) => inner.ResumePools(stop, log);

    public Task<bool> StopUiAsync(Action<string> log, CancellationToken ct) => inner.StopUiAsync(log, ct);

    public StartedProcess StartPool(string exe, PoolRunCommand command, Action<string> log) => inner.StartPool(exe, command, log);

    public StartedProcess StartUi(string exe, Action<string> log) => inner.StartUi(exe, log);

    public void Stop(IEnumerable<StartedProcess> processes, Action<string> log) => inner.Stop(processes, log);

    public Task<bool> IsHealthyAsync(IReadOnlyList<StartedProcess> started, bool uiExpected, DateTimeOffset since, CancellationToken ct) => inner.IsHealthyAsync(started, uiExpected, since, ct);

    public Task<int> RepointSchedulesAsync(string exe, Action<string> log, CancellationToken ct) => inner.RepointSchedulesAsync(exe, log, ct);

    public void RecordEvent(string text) => inner.RecordEvent(text);
}
