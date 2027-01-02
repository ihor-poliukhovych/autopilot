using System.Text.RegularExpressions;
using Autopilot.Core.Facts;

namespace Autopilot.ClaudeCode.TestSlots;

/// <summary>How long the hook waits for a test slot (ADR 0343).</summary>
/// <param name="NoAnswer">A runner that gives no sign of life for this long is gone: the call goes on without a slot.</param>
/// <param name="MaxWait">The longest wait for a slot. After it the call goes on without one, so nothing holds an agent for ever.</param>
/// <param name="Poll">The pause between two looks at the answer.</param>
public sealed record AgentTestSlotTiming(TimeSpan NoAnswer, TimeSpan MaxWait, TimeSpan Poll)
{
    public static AgentTestSlotTiming Default { get; } = new(TimeSpan.FromSeconds(60), TimeSpan.FromHours(6), TimeSpan.FromMilliseconds(250));
}

/// <summary>
/// The files with which the hook of an agent's full test run asks the runner for a test slot (ADR 0343). They are in
/// <see cref="FolderName"/> of the run folder, which the runner makes when it can answer. One request has the name of its tool
/// call and these files: <c>.alive</c>, held open by the hook, so the operating system says whether it still waits; <c>.ask</c>, the
/// request; <c>.answer</c>, the runner's sign of life and then <see cref="Go"/>; <c>.taken</c>, the hook lets the command start;
/// <c>.end</c>, the command ended.
/// </summary>
public static partial class AgentTestSlotFiles
{
    public const string FolderName = "test-slot";

    /// <summary>The answer that gives the slot. Every other answer only shows that the runner lives.</summary>
    public const string Go = "go";

    internal const string Alive = ".alive";
    internal const string Ask = ".ask";
    internal const string Answer = ".answer";
    internal const string Taken = ".taken";
    internal const string End = ".end";

    private static readonly string[] Extensions = [Ask, Answer, Taken, End, Alive];

    public static string FolderIn(string runDirectory) => Path.Combine(runDirectory, FolderName);

    /// <summary>The name of a request: the id of the tool call, or a new one when the call has none that is a plain file name.</summary>
    internal static string NameOf(string? toolUseId) =>
        toolUseId is not null && PlainName().IsMatch(toolUseId) ? toolUseId : "call-" + Guid.NewGuid().ToString("N");

    [GeneratedRegex("^[A-Za-z0-9_-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex PlainName();

    /// <summary>The command of this tool call ended. Does nothing for a call that holds no slot.</summary>
    public static void EndCall(string runDirectory, string? toolUseId)
    {
        var folder = FolderIn(runDirectory);
        if (toolUseId is not null && PlainName().IsMatch(toolUseId) && File.Exists(Path.Combine(folder, toolUseId + Taken)))
        {
            TryWrite(Path.Combine(folder, toolUseId + End), string.Empty);
        }
    }

    /// <summary>
    /// The agent makes another tool call, so a command that took a slot before has ended: Claude Code runs shell commands one
    /// after the other. It frees the slot when the hook after the command did not run. A request that still waits stays.
    /// </summary>
    public static void EndEarlierCalls(string runDirectory)
    {
        var folder = FolderIn(runDirectory);
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var taken in Directory.EnumerateFiles(folder, "*" + Taken))
        {
            TryWrite(Path.ChangeExtension(taken, End), string.Empty);
        }
    }

    /// <summary>Writes the whole text at once, so a reader never sees half of it. False when it could not be written.</summary>
    internal static bool TryWrite(string path, string text)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temporary);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The runner remembers a finished request, and the whole folder goes when the run ends.
        }
    }

    internal static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It is being replaced right now: the next look reads it.
            return null;
        }
    }

    /// <summary>True while the hook of this request runs: it holds the file, and the operating system lets go of it when the hook ends.</summary>
    internal static bool HookRuns(string folder, string name)
    {
        using var mine = GateTestSlots.TryHold(Path.Combine(folder, name + Alive));
        return mine is null;
    }

    internal static void Delete(string folder, string name)
    {
        foreach (var extension in Extensions)
        {
            TryDelete(Path.Combine(folder, name + extension));
        }
    }
}
