namespace Autopilot.Core.Gate;

/// <summary>Who wrote the text an override is read from. Only a human or the master may set a limit.</summary>
public enum GateOverrideSource
{
    Human,
    Master,
    Agent,
}

/// <summary>
/// A task's own gate limits, from <c>Gate: files=N source=N tests=N</c> in the first lines of its body.
/// A null value means the task sets nothing for that limit.
/// </summary>
public sealed record TaskGateOverride(int? MaxFilesChanged = null, int? MaxSourceLinesChanged = null, int? MaxTestLinesChanged = null)
{
    public bool IsEmpty => MaxFilesChanged is null && MaxSourceLinesChanged is null && MaxTestLinesChanged is null;
}

/// <summary>The override that counts, plus warnings for everything that was ignored.</summary>
public sealed record TaskGateOverrideResult(TaskGateOverride Override, IReadOnlyList<string> Warnings)
{
    public static TaskGateOverrideResult None { get; } = new(new TaskGateOverride(), []);
}

public static class TaskGateOverrideParser
{
    /// <summary>How many leading lines of the body are searched for the Gate line.</summary>
    public const int FirstLines = 5;

    /// <summary>
    /// The override for a run: read from the body as it was when the run started (before any agent worked), which a
    /// person or the master wrote. If the body now has a different Gate line, something changed it during the run
    /// (the agent); that edit is ignored and named in a warning.
    /// </summary>
    public static TaskGateOverrideResult ParseForRun(string? bodyAtStart, string? bodyNow)
    {
        var trusted = Parse(bodyAtStart, GateOverrideSource.Human);
        var current = Parse(bodyNow, GateOverrideSource.Human);
        if (current.Override == trusted.Override)
            return trusted;

        var agent = Parse(bodyNow, GateOverrideSource.Agent);
        return new(trusted.Override, [.. trusted.Warnings, .. agent.Warnings]);
    }

    /// <summary>
    /// Reads the <c>Gate:</c> line from the first lines of a task body. An invalid or non-positive value is
    /// ignored for that limit (the project value applies) and named in a warning. An override from the agent
    /// is ignored whole, with a warning, so an agent cannot raise its own limit.
    /// </summary>
    public static TaskGateOverrideResult Parse(string? body, GateOverrideSource source)
    {
        if (string.IsNullOrWhiteSpace(body))
            return TaskGateOverrideResult.None;

        var line = body.Split('\n').Take(FirstLines).Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("Gate:", StringComparison.OrdinalIgnoreCase));
        if (line is null)
            return TaskGateOverrideResult.None;

        if (source == GateOverrideSource.Agent)
            return new(new TaskGateOverride(), ["Gate override ignored: it was written by the agent working the task; only a person or the master may set gate limits."]);

        var warnings = new List<string>();
        int? files = null, src = null, tests = null;
        foreach (var token in line["Gate:".Length..].Split([' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = token.Split('=', 2);
            var key = parts[0].ToLowerInvariant();
            if (parts.Length != 2 || key is not ("files" or "source" or "tests"))
            {
                warnings.Add($"Gate override: '{token}' is not files=N, source=N or tests=N; ignored.");
                continue;
            }

            if (!int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) || value <= 0)
            {
                warnings.Add($"Gate override: {key}={parts[1]} is not a positive whole number; the project value is used.");
                continue;
            }

            switch (key)
            {
                case "files": files = value; break;
                case "source": src = value; break;
                default: tests = value; break;
            }
        }

        return new(new TaskGateOverride(files, src, tests), warnings);
    }
}
