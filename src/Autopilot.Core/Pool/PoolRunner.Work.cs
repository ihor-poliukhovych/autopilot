using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

public sealed partial class PoolRunner
{
    private Task<Processed> Work(string id, bool unattended, Func<string?, string, string?> reserve, List<PoolDecision> decisions, List<string> bugs, List<string> cleanedUp, PoolDecisionLimit decisionLimit, Action<PoolRunEvent, string?, string?> record, Func<string, Task> aheadWait, CancellationToken ct) =>
        Task.Run(() => WorkAsync(id, unattended, reserve, decisions, bugs, cleanedUp, decisionLimit, record, aheadWait, ct), CancellationToken.None);

    // Task 745: a file of the task held by another process, or a git lock, is gone after a while. The same task is tried
    // again after a pause (30 s, then 2 min, plus jitter; transientLock.retries) without using a retry; after the last try it is parked with
    // the TransientLock code, which the re-check puts back.
    private async Task<Processed> WorkAsync(string id, bool unattended, Func<string?, string, string?> reserve, List<PoolDecision> decisions, List<string> bugs, List<string> cleanedUp, PoolDecisionLimit decisionLimit, Action<PoolRunEvent, string?, string?> record, Func<string, Task> aheadWait, CancellationToken ct)
    {
        var hostTries = 0;
        for (var retry = 0; ; retry++)
        {
            try
            {
                var worked = await WorkOnceAsync(id, unattended, reserve, decisions, bugs, cleanedUp, decisionLimit, record, aheadWait, ct).ConfigureAwait(false);
                _signInRetries.TryRemove(id, out _);
                return worked;
            }
            catch (SignInRetryException)
            {
                // ADR 0074: the sign-in is out and another one can take the task: the same task starts again at once, no failure and no retry counted.
                retry--;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && HostFailures.Is(ex))
            {
                if (await HostFailedAsync(id, ex.Message, hostTries++, unattended, record, ct).ConfigureAwait(false) is { } stoppedByHost)
                {
                    return stoppedByHost;
                }

                retry--;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && TransientLocks.Is(ex))
            {
                var held = $"Interrupted: a file or folder of the task is in use by another process ({ex.Message}).";
                if (retry >= _options.Config().OnFailure.PolicyFor(StepFailureKind.TransientLock).Retries)
                {
                    var reason = $"{held} It was tried {retry + 1} time(s) with a pause between, without using a retry; it can be tried again.";
                    _options.State?.Park(id, null, reason, _options.Clock.GetUtcNow(), ParkCode.TransientLock);
                    return new Processed(BucketParked, new ImplementResult(id, ImplementOutcome.Failed, reason), null, false, reason);
                }

                var wait = FreeWait(StepFailureKind.TransientLock, retry);
                _options.State?.SetSlot(id, "waiting", $"{held} Tried again in {Seconds(wait)} s.", _options.Clock.GetUtcNow());
                await WaitAsync(wait, ct).ConfigureAwait(false);
            }
        }
    }

    // ADR 0074: true when the failure is a usage limit or a lost login and a sign-in that is not out can take the task. The
    // runner has taken the failed sign-in out of the rotation. Each task may move on at most once per sign-in, so a failure that
    // took no sign-in out cannot loop. False with no sign-in added: the pool pauses as it always did.
    private bool RetryOnAnotherSignIn(string id, string? message, AgentFailureKind? kind)
    {
        if (_options.SignIns is not { HasConfigured: true } rotation
            || !InfrastructureErrors.IsAccountProblem(InfrastructureErrors.ClassifyKind(kind, message))
            || !rotation.AnyAvailable())
        {
            return false;
        }

        return _signInRetries.AddOrUpdate(id, 1, (_, n) => n + 1) <= rotation.List().Count;
    }

    private static readonly TimeSpan HostFailureWindow = TimeSpan.FromSeconds(60);
    private const int HostPauseMinutes = 5;

    // ADR 0070: Windows stopped a child process. Like a held lock the task is tried again after a pause without using a
    // retry. When another task met the same within a minute, or the free tries are used up, the host is at fault: the pool
    // pauses and the task stays queued. Only a task that did so through maxHelperPauses pauses is parked (the re-check puts
    // it back). Null: try the task again.
    private async Task<Processed?> HostFailedAsync(string id, string message, int tried, bool unattended, Action<PoolRunEvent, string?, string?> record, CancellationToken ct)
    {
        var failedAt = _options.Clock.GetUtcNow();
        bool several;
        lock (_hostFailures)
        {
            _hostFailures[id] = failedAt;
            several = _hostFailures.Any(f => f.Key != id && (failedAt - f.Value).Duration() <= HostFailureWindow);
        }

        var config = _options.Config();
        var start = HostFailures.ReasonStart(message);
        // ADR 0309: a kill from outside is tried once more only; a second one at once says the machine is the cause.
        var freeTries = config.OnFailure.PolicyFor(StepFailureKind.TransientLock).Retries;
        if (AgentKill.IsOutside(message))
        {
            freeTries = Math.Min(freeTries, 1);
        }

        if (!several && tried < freeTries)
        {
            var wait = FreeWait(StepFailureKind.TransientLock, tried);
            _options.State?.SetSlot(id, "waiting", $"{start}. Tried again in {Seconds(wait)} s.", _options.Clock.GetUtcNow());
            await WaitAsync(wait, ct).ConfigureAwait(false);
            // Another slot may have paused the pool for the same reason while this one waited.
            if (_options.State?.CurrentPause() is not { } paused || !HostFailures.IsReason(paused.Reason))
            {
                return null;
            }
        }

        var now = _options.Clock.GetUtcNow();
        if (!several && _options.State?.CurrentPause() is null)
        {
            var pauses = _hostPauses.AddOrUpdate(id, 1, (_, n) => n + 1);
            if (pauses > config.OnFailure.MaxHelperPauses)
            {
                _hostPauses.TryRemove(id, out _);
                var park = $"{start}, also after {pauses - 1} pause(s) of the pool: {message} It can be tried again; no retry was used.";
                _options.State?.Park(id, null, park, now, ParkCode.HostFailure);
                return new Processed(BucketParked, new ImplementResult(id, ImplementOutcome.Failed, park), null, false, park);
            }
        }

        var reason = $"{start} ({AgentFailure.FirstUsefulLine(message)})";
        if (unattended && _options.State?.CurrentPause() is null)
        {
            var retryAt = now.AddMinutes(HostPauseMinutes);
            _options.State?.Pause(reason, retryAt, now);
            record(PoolRunEvent.PauseInfrastructure, null, $"{reason} Paused {PoolPause.Length(retryAt, now, _options.Clock.LocalTimeZone)}.");
        }

        return new Processed(BucketStopped, null, $"Stopped at {id}: {reason}", true, reason, Paused: unattended);
    }

    // The pause before free try number retry + 1 of a kind, with up to a fifth more as jitter, so tries do not line up.
    private TimeSpan FreeWait(StepFailureKind kind, int retry) => Answering.FreeWait(kind, retry);

    private Task WaitAsync(TimeSpan wait, CancellationToken ct) => Answering.WaitAsync(wait, ct);

    private static string Seconds(TimeSpan wait) => ((int)wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
}
