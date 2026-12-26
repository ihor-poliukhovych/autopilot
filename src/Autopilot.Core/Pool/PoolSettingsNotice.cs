namespace Autopilot.Core.Pool;

/// <summary>
/// Task 1203: a running pool reads the <c>pool</c> settings again before each task, but reads every other setting (the
/// gate included) once, when the run starts. When autopilot.json was written after the run started, a person is told.
/// </summary>
public static class PoolSettingsNotice
{
    public const string Text =
        "autopilot.json changed after this pool run started. The pool settings are read again before each task; " +
        "all other changes, the gate settings included, apply from the next pool run.";

    /// <summary>True when the settings file was last written after the run started. False without a live run or a file.</summary>
    public static bool ChangedAfterStart(bool runAlive, DateTimeOffset? runStartedAt, string settingsFile)
    {
        if (!runAlive || runStartedAt is not { } started || !File.Exists(settingsFile))
        {
            return false;
        }

        return new DateTimeOffset(File.GetLastWriteTimeUtc(settingsFile), TimeSpan.Zero) > started;
    }
}
