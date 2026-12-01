using Autopilot.Core.Updates;
using Microsoft.Extensions.Hosting;

namespace Autopilot.Web;

/// <summary><c>Force</c> starts the update although work runs: the person saw the warning and chose to continue.</summary>
public sealed record UpdateStartBody(bool? Force = null);

/// <summary><c>Now</c> also stops the tasks already running ("Pause now").</summary>
public sealed record PoolPauseBody(bool? Now = null);

public sealed record UpdateSettingsBody(bool? CheckEnabled, string? ClonePath = null, bool? SetClone = null);

/// <summary>
/// The Update button: what version runs, whether a newer release exists, and the update itself. The check asks the
/// release feed at most once a day (or when a person presses "Check for updates") and only when it is switched on.
/// </summary>
public sealed class UpdateOperations(WebUiOptions options, IHostApplicationLifetime lifetime)
{
    private readonly UpdateService _service = new(options.Workspace, options.Updates);
    private readonly Lock _gate = new();
    private bool _running;
    private UpdateResult? _last;

    public async Task<object> StatusAsync(bool force, CancellationToken ct) => View(await _service.StatusAsync(force, ct).ConfigureAwait(false));

    public object SaveSettings(UpdateSettingsBody body)
    {
        if (body.CheckEnabled is null && body.SetClone is not true)
        {
            throw new ArgumentException("Say whether the daily check is on (checkEnabled: true or false), or give the clone (setClone: true, clonePath).");
        }

        if (body.CheckEnabled is { } on)
        {
            _service.Settings.SetEnabled(on);
        }

        if (body.SetClone is true)
        {
            _service.Settings.SetClone(body.ClonePath);
        }

        return View(_service.Snapshot());
    }

    /// <summary>Starts the update in the background. Refuses at once when there is nothing newer, and while work runs unless <paramref name="force"/>.</summary>
    public object Start(bool force = false)
    {
        var status = _service.Snapshot();
        if (status.Latest is not { } release)
        {
            throw new ConflictException("There is nothing newer on main to install. Press \"Check for updates\" first.");
        }

        if (!force && UpdateGuard.Sentence(Busy()) is { } busy)
        {
            throw new ConflictException(busy);
        }

        lock (_gate)
        {
            if (_running)
            {
                throw new ConflictException("An update is already running.");
            }

            _running = true;
            _last = null;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var (file, arguments) = (options.Program.File, options.Program.Arguments);
                var restart = new UpdateRestart(file, [.. arguments, "ui", "--no-open", "--workspace", options.Workspace.Root]);
                var result = await _service.ApplyAsync(release, null, restart, force, CancellationToken.None).ConfigureAwait(false);
                lock (_gate)
                {
                    _last = result;
                }

                if (result.State == UpdateState.Updated)
                {
                    options.Launcher.Launch(file, [.. arguments, "ui", "restart", "--workspace", options.Workspace.Root], options.Workspace.Root);
                }
                else if (result.State == UpdateState.Scheduled)
                {
                    // The helper waits for this process to exit, so it can replace the files.
                    await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    lifetime.StopApplication();
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    _last = new UpdateResult(UpdateState.Failed, $"The update stopped: {ex.Message}");
                }
            }
            finally
            {
                lock (_gate)
                {
                    _running = false;
                }
            }
        });
        return new { started = true, head = release.HeadShort };
    }

    public object Progress()
    {
        var progress = _service.ReadProgress();
        UpdateResult? last;
        bool running;
        lock (_gate)
        {
            last = _last;
            running = _running;
        }

        // After the UI restarted the in-memory result is gone; the log's last line still says how it ended.
        var result = progress.Result;
        var tag = result is null ? null : result.Split(' ', 2)[0];
        return new
        {
            running,
            lines = progress.Lines,
            result = tag,
            message = last?.Message ?? (result is null ? null : result.Split(' ', 2).ElementAtOrDefault(1)),
            command = last?.Command,
            state = last?.State.ToString().ToLowerInvariant(),
            current = _service.Current.Number,
        };
    }

    private IReadOnlyList<BusyProject> Busy() => UpdateGuard.Busy(options.Workspace, options.Updates?.IsProcessAlive ?? options.IsProcessAlive, (options.Updates?.Now ?? (() => DateTimeOffset.UtcNow))());

    private object View(UpdateStatus status) => new
    {
        current = new { number = status.Current.Number, commit = status.Current.Commit, display = status.Current.Display },
        checkEnabled = status.CheckEnabled,
        checkedAt = status.CheckedAt,
        latest = status.Latest is null ? null : new { head = status.Latest.HeadShort, behind = status.Latest.Behind, compareUrl = status.Latest.CompareUrl, commits = status.Latest.Commits.Select(c => new { sha = c.Sha, subject = c.Subject }) },
        clone = status.ClonePath,
        cloneSource = status.CloneSource,
        install = status.Install == InstallKind.GlobalTool ? "tool" : "other",
        outcome = status.Outcome?.ToString().ToLowerInvariant(),
        busy = Busy().Select(b => new { key = b.Key, reason = b.Reason }),
        manualCommands = UpdateService.ManualCommands(status.ClonePath),
    };
}
