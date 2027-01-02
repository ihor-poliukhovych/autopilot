namespace Autopilot.ClaudeCode.TestSlots;

/// <summary>One wait for a test slot: the run's time limit stands still, and who started the run is told. Dispose it when the wait ends.</summary>
internal sealed class TestSlotPause : IDisposable
{
    private readonly IDisposable _pause;
    private readonly IDisposable? _told;

    public TestSlotPause(AgentRunDeadline deadline, Func<IDisposable>? tell)
    {
        _pause = deadline.Pause();
        try
        {
            _told = tell?.Invoke();
        }
        catch (Exception)
        {
            // Showing the wait is optional; the wait itself goes on.
        }
    }

    public void Dispose()
    {
        _pause.Dispose();
        try
        {
            _told?.Dispose();
        }
        catch (Exception)
        {
            // As above: a failing display never costs the agent its slot.
        }
    }
}
