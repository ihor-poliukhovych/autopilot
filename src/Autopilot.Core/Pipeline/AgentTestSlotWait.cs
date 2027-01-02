using Autopilot.Core.Facts;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The agent of a task waits for a test slot until this is disposed (ADR 0343). The pool slot shows the same step as for a gate
/// that waits, and the time is stored as waiting, so it does not count against the task's hours (ADR 0052).
/// </summary>
internal sealed class AgentTestSlotWait : IDisposable
{
    private readonly string _id;
    private readonly string _role;
    private readonly Action<GateStepNote?> _reportStep;
    private readonly Action<string> _write;
    private readonly Action<string, DateTimeOffset, TimeSpan>? _waited;
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _since;

    public AgentTestSlotWait(string id, string role, Action<GateStepNote?> reportStep, Action<string> write,
        Action<string, DateTimeOffset, TimeSpan>? waited, TimeProvider? clock = null)
    {
        _id = id;
        _role = role;
        _reportStep = reportStep;
        _write = write;
        _waited = waited;
        _clock = clock ?? TimeProvider.System;
        _since = _clock.GetUtcNow();
        _write($"{id}: the {role} {GateTestSlots.StepName} before its full test run");

        // No command runs, so there is no time limit to show.
        _reportStep(new GateStepNote(GateTestSlots.StepName, _since, 0));
    }

    public void Dispose()
    {
        _reportStep(null);
        var waited = _clock.GetUtcNow() - _since;
        _write($"{_id}: the {_role} waited {GateFactsCollector.WaitText(waited)} for a test slot; that is waiting, not the task's own time");
        try
        {
            _waited?.Invoke(_id, _since, waited);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _write($"{_id}: the {_role}'s waiting time could not be stored: {ex.Message}");
        }
    }
}
