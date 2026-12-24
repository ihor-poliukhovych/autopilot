using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>
/// What the claim keeper needs from the pool and the triage, which live outside the core library (ADR 0261): whether a step of a
/// task runs now (an edit waits), whether the task waits for a person's answer, what to do after the answer is recorded, and where
/// the comments cursor is kept.
/// </summary>
public sealed class HttpClaimHooks
{
    /// <summary>True while a step of the task runs: an edit from the source waits until it ends.</summary>
    public Func<LocalTask, bool>? IsRunning { get; init; }

    /// <summary>True when the task waits for a person's answer (its triage is needs-human).</summary>
    public Func<LocalTask, CancellationToken, Task<bool>>? AwaitsAnswer { get; init; }

    /// <summary>Called after an answer was recorded: triages the task again, as <c>task answer</c> does.</summary>
    public Func<LocalTask, CancellationToken, Task>? Answered { get; init; }

    /// <summary>Where the comments cursor of the claimed list is kept between calls.</summary>
    public SourceCursorStore? Cursor { get; init; }
}

/// <summary>The <c>?after=</c> cursor of the claimed list, kept in a small file of the project's workspace folder.</summary>
public sealed class SourceCursorStore(string path)
{
    public string? Read() => File.Exists(path) && File.ReadAllText(path).Trim() is { Length: > 0 } text ? text : null;

    public void Write(string cursor)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, cursor);
    }
}
