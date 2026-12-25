using System.Text.Json;
using Autopilot.Core.Local;
using Autopilot.Core.Runs;

namespace Autopilot.Core.Sync;

/// <summary>The gate's verdict for a task (<c>passed</c> or <c>rejected</c>) and a short summary of why.</summary>
public sealed record TaskGateProgress(string Verdict, string? Summary)
{
    /// <summary>The same, without a summary that looks like it holds a secret: that text never leaves the machine.</summary>
    public TaskGateProgress WithoutSecrets() => Summary is { } text && WriteBackTemplate.HoldsSecret(text) ? this with { Summary = null } : this;
}

/// <summary>The cost of a task so far: <see cref="Amount"/> in <see cref="Currency"/>; <see cref="Mark"/> says what the number is.</summary>
public sealed record TaskCostProgress(decimal Amount, string Currency, string Mark);

/// <summary>
/// What an outside system needs to show a task's progress without reading Autopilot's own pages: the attempt number, the
/// gate's verdict and the cost so far. Each part is null when nothing is known yet.
/// </summary>
public sealed record TaskProgress(int? Attempt, TaskGateProgress? Gate, TaskCostProgress? Cost)
{
    /// <summary>The cost is the CLI's own API-price equivalent, not a bill; a step that reported none makes the total incomplete.</summary>
    public const string CostMark = "api-price-equivalent";

    /// <summary>Reads the progress of a task from the workspace database and the run folder. Never throws.</summary>
    public static TaskProgress? Read(Workspace.Workspace workspace, string projectKey, string repoRoot, string? dataFolder, string taskId)
    {
        try
        {
            var attempt = new PipelineRunStore(workspace, projectKey).Current(taskId)?.Attempt;
            var runs = new AgentRunStore(workspace, projectKey).ForTask(taskId);
            TaskCostProgress? cost = null;
            if (runs.Count > 0)
            {
                var total = AgentRunStore.Total(runs);
                cost = new TaskCostProgress(total.CostUsd, "USD", total.RunsWithoutCost > 0 ? CostMark + ",incomplete" : CostMark);
            }

            return new TaskProgress(attempt, ReadGate(ProjectPaths.RunFolder(repoRoot, taskId, dataFolder)), cost);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null; // Progress is extra: a store that cannot be read never stops an event.
        }
    }

    /// <summary>The verdict and a short summary from <c>gate.json</c> of a run folder, or null when there is none.</summary>
    public static TaskGateProgress? ReadGate(string runFolder)
    {
        try
        {
            var file = Path.Combine(runFolder, GateReport.FileName);
            if (!File.Exists(file))
            {
                return null;
            }

            using var json = JsonDocument.Parse(File.ReadAllText(file));
            var root = json.RootElement;
            if (!root.TryGetProperty("outcome", out var outcome))
            {
                return null;
            }

            var verdict = outcome.ValueKind == JsonValueKind.Number
                ? (outcome.GetInt32() == 0 ? "passed" : "rejected")
                : outcome.GetString()?.ToLowerInvariant();
            if (verdict is null)
            {
                return null;
            }

            string? summary = null;
            if (root.TryGetProperty("findings", out var findings) && findings.ValueKind == JsonValueKind.Array)
            {
                var messages = findings.EnumerateArray()
                    .Select(f => f.TryGetProperty("message", out var m) ? m.GetString() : null)
                    .Where(m => !string.IsNullOrWhiteSpace(m)).Take(3).ToList();
                if (messages.Count > 0)
                {
                    summary = string.Join(" ", messages);
                }
            }

            summary ??= verdict == "passed" ? "The gate passed." : "The gate rejected the change.";
            return new TaskGateProgress(verdict, summary.Length <= 500 ? summary : summary[..500]);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
