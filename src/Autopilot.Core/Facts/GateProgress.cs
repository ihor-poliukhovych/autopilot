using System.Globalization;

namespace Autopilot.Core.Facts;

/// <summary>
/// Where the merge gate reports what it is doing while it runs: a line for the task's run log at the start
/// and the end of each command, and the step a slot shows in <c>pool status</c>. The gate sets it for the task it
/// runs (<see cref="Begin"/>) and <see cref="GateFactsCollector"/> reads it, so the facts collector keeps its interface.
/// </summary>
public sealed class GateProgress(Action<string> writeLog, Action<GateStepNote?> reportStep, TimeProvider? clock = null, Action<string, bool>? reportCheck = null, Action<string>? reportCheckStart = null, SlowStepWatch? slowSteps = null, Action<string>? reportSlow = null, Action<DateTimeOffset, TimeSpan>? reportWait = null)
{
    private static readonly AsyncLocal<GateProgress?> Scope = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // The gate runs the test projects of a checkout at the same time: the log lines and the step a slot shows come
    // from several threads. The lock keeps each line whole, and the step shown is the latest that is still running.
    private readonly Lock _lock = new();
    private readonly List<GateStepNote> _running = [];
    private readonly Dictionary<(string Step, DateTimeOffset Since), string> _commands = [];

    /// <summary>The progress of the gate running in this flow of execution; null when there is none.</summary>
    public static GateProgress? Current => Scope.Value;

    /// <summary>Makes <paramref name="progress"/> the current one until the result is disposed.</summary>
    public static IDisposable Begin(GateProgress progress)
    {
        var before = Scope.Value;
        Scope.Value = progress;
        return new Restore(before);
    }

    /// <summary>A command starts: one line with the time, the command and its limit, and the step the slot shows.</summary>
    public DateTimeOffset Started(string label, string step, string command, TimeSpan limit)
    {
        var now = _clock.GetUtcNow();
        var note = new GateStepNote(step, now, (int)Math.Ceiling(limit.TotalMinutes));
        lock (_lock)
        {
            Write($"{Stamp(now)} {label} {step} started (limit {Minutes(limit)} min): {command}");
            _running.Add(note);
            _commands[(step, now)] = command;
            reportStep(note);
        }

        return now;
    }

    /// <summary>The command ended: one line with the outcome and how long it took.</summary>
    public void Ended(string label, string step, DateTimeOffset started, string outcome)
    {
        var now = _clock.GetUtcNow();
        string command;
        lock (_lock)
        {
            _commands.Remove((step, started), out var known);
            command = known ?? string.Empty;
            Write($"{Stamp(now)} {label} {step} {outcome} after {Minutes(now - started)} min");
            var at = _running.FindIndex(n => n.Name == step && n.Since == started);
            if (at >= 0)
            {
                _running.RemoveAt(at);
            }

            reportStep(_running.Count > 0 ? _running[^1] : null);
        }

        CheckSlow(label, step, command, now - started, outcome, now);
    }

    /// <summary>
    /// The gate waits for a test slot until the result is disposed: the pool slot shows it, and the time is written to the gate
    /// progress and reported, so it does not count against the task's hours.
    /// </summary>
    public IDisposable SlotWait(string label)
    {
        var since = _clock.GetUtcNow();
        // No command runs, so there is no time limit to show.
        var note = new GateStepNote(GateTestSlots.StepName, since, 0);
        lock (_lock)
        {
            _running.Add(note);
            reportStep(note);
        }

        return new Wait(this, label, note);
    }

    private void WaitEnded(string label, GateStepNote note)
    {
        var now = _clock.GetUtcNow();
        var waited = now - note.Since;
        lock (_lock)
        {
            _running.Remove(note);
            Write($"{Stamp(now)} {label} waited {Minutes(waited)} min for a test slot");
            reportStep(_running.Count > 0 ? _running[^1] : null);
        }

        reportWait?.Invoke(note.Since, waited);
    }

    /// <summary>A step that took over twice the median of the earlier runs of this project writes one slow-step line. Never throws.</summary>
    private void CheckSlow(string label, string step, string command, TimeSpan took, string outcome, DateTimeOffset now)
    {
        if (slowSteps is null || outcome.StartsWith("skipped", StringComparison.Ordinal) || outcome.StartsWith("stopped", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            if (slowSteps.Check(label, step, command, took, now) is { } slow)
            {
                var line = SlowStepWatch.Line(slow);
                lock (_lock)
                {
                    Write($"{Stamp(now)} {line}");
                }

                reportSlow?.Invoke(line);
            }
        }
        catch (Exception)
        {
            // The gate never fails or waits because of this.
        }
    }

    /// <summary>A check of the gate starts (<see cref="GateCheckLog"/>).</summary>
    public void CheckStarted(string name) => reportCheckStart?.Invoke(name);

    /// <summary>A check of the gate has its result (<see cref="GateCheckLog"/>).</summary>
    public void Check(string name, bool passed) => reportCheck?.Invoke(name, passed);

    /// <summary>Any other line for the gate log (a skipped step, a wait).</summary>
    public void Note(string text)
    {
        lock (_lock)
        {
            Write($"{Stamp(_clock.GetUtcNow())} {text}");
        }
    }

    private void Write(string line)
    {
        try { writeLog(line); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The log is for a person; a failed write never stops the gate. */ }
    }

    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static string Minutes(TimeSpan span) => string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, (int)Math.Round(span.TotalMinutes))}");

    private sealed class Wait(GateProgress progress, string label, GateStepNote note) : IDisposable
    {
        public void Dispose() => progress.WaitEnded(label, note);
    }

    private sealed class Restore(GateProgress? before) : IDisposable
    {
        public void Dispose() => Scope.Value = before;
    }
}

/// <summary>What the gate does now: the command's short name ("build", "test") or a wait, when it started and the minutes it may take (0 for a wait).</summary>
public sealed record GateStepNote(string Name, DateTimeOffset Since, int LimitMinutes);
