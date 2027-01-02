namespace Autopilot.Core.Pool;

/// <summary>What the start scheduled for the end of a usage limit, or for the next try of an ended plan (ADR 0349), has to do.</summary>
public enum LimitRestart
{
    /// <summary>The limit pause has passed: run the pool.</summary>
    Run,

    /// <summary>The limit pause still lasts: do nothing, keep the job.</summary>
    TooEarly,

    /// <summary>There is no such pause any more (resumed, run since, or paused by a person): remove the job.</summary>
    Obsolete,
}

public static class UsageLimitRestart
{
    public static LimitRestart Decide(PoolPause? pause, DateTimeOffset now) =>
        pause is not { AccountEndsByItself: true, RetryAt: { } retry } ? LimitRestart.Obsolete
        : retry > now ? LimitRestart.TooEarly
        : LimitRestart.Run;
}
