using System.Globalization;
using System.Text.Json;

namespace Autopilot.Core.Facts;

/// <summary>One gate step that took more than twice the median of the earlier runs of the same project (task 1189).</summary>
public sealed record SlowStep(string Label, string Step, string Command, double Seconds, double MedianSeconds, int Runs, DateTimeOffset At, string Machine);

/// <summary>
/// Keeps how long each gate step took per project and step (<c>gate-step-times.json</c> in the project folder of the workspace,
/// the last <see cref="Keep"/> runs of each) and says when a step is slow against them. A slow step is written to the run folder
/// as <c>slow-steps.json</c>, which the Web API returns for the pipeline page. Nothing here may fail or slow a gate: every error is swallowed.
/// </summary>
public sealed partial class SlowStepWatch(string historyFile, string runFolder, Func<string>? machine = null)
{
    public const int Keep = 10;
    public const int MinRuns = 3;
    public const int MaxKeys = 100;
    public const double Factor = 2;
    public const string FileName = "slow-steps.json";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly Lock Gate = new();

    /// <summary>
    /// Stores the time of a step and returns the slow-step record when it was more than twice the median of at least
    /// <see cref="MinRuns"/> earlier runs (at most <see cref="Keep"/>); otherwise null.
    /// </summary>
    public SlowStep? Check(string label, string step, string command, TimeSpan took, DateTimeOffset now)
    {
        try
        {
            // The command is part of the key: the gate runs several test projects under one step name, and their times differ.
            var key = $"{label} {step} {StableCommand(command)}";
            var seconds = took.TotalSeconds;
            List<double> prior;
            lock (Gate)
            {
                var all = ReadHistory();
                prior = all.TryGetValue(key, out var list) ? list : [];
                var next = new List<double>(prior) { seconds };
                all.Remove(key);
                all[key] = [.. next.Skip(Math.Max(0, next.Count - Keep))];
                while (all.Count > MaxKeys)
                {
                    all.Remove(all.Keys.First());
                }

                WriteHistory(all);
            }

            if (prior.Count < MinRuns)
            {
                return null;
            }

            var median = Median(prior);
            if (median <= 0 || seconds <= Factor * median)
            {
                return null;
            }

            var found = new SlowStep(label, step, command, seconds, median, prior.Count, now, DescribeMachine());
            Append(found);
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The command without the parts that change on every run: the trx logger and its results folder (a new folder with a GUID
    /// each run, under the task's worktree), so the same test project has one history.
    /// </summary>
    public static string StableCommand(string command)
    {
        var text = ResultsDirectory().Replace(command ?? string.Empty, " ");
        text = Logger().Replace(text, " ");
        return Spaces().Replace(text, " ").Trim();
    }

    [System.Text.RegularExpressions.GeneratedRegex("""\s--results-directory(?:[\s=]+)(?:"[^"]*"|'[^']*'|\S+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex ResultsDirectory();

    [System.Text.RegularExpressions.GeneratedRegex("""\s--logger(?:[\s=:]+)(?:"[^"]*"|'[^']*'|\S+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Logger();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")]
    private static partial System.Text.RegularExpressions.Regex Spaces();

    /// <summary>The line for gate-progress.txt and the pool log.</summary>
    public static string Line(SlowStep s) =>
        $"slow step: {s.Label} {s.Step} took {Text(s.Seconds)} ({s.Command}), median of the last {s.Runs} runs {Text(s.MedianSeconds)} ({(s.Seconds / s.MedianSeconds).ToString("0.0", CultureInfo.InvariantCulture)}x); {s.Machine}";

    /// <summary>"51 min 34 s" or "45 s".</summary>
    public static string Text(double seconds)
    {
        var total = (int)Math.Round(seconds);
        return total >= 60 ? $"{total / 60} min {total % 60} s" : $"{total} s";
    }

    /// <summary>The slow steps stored for a run folder, oldest first; none when the file is missing or unreadable.</summary>
    public static IReadOnlyList<SlowStep> Read(string runFolder)
    {
        try
        {
            var file = Path.Combine(runFolder, FileName);
            return File.Exists(file) ? JsonSerializer.Deserialize<List<SlowStep>>(File.ReadAllText(file), Options) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private string DescribeMachine()
    {
        try
        {
            return (machine ?? MachineSnapshot.Describe)();
        }
        catch (Exception)
        {
            return "cpu load unknown, free memory unknown, other dotnet/testhost processes unknown";
        }
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private void Append(SlowStep step)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(runFolder);
            var all = Read(runFolder).ToList();
            all.Add(step);
            File.WriteAllText(Path.Combine(runFolder, FileName), JsonSerializer.Serialize(all, Options));
        }
    }

    private Dictionary<string, List<double>> ReadHistory()
    {
        try
        {
            return File.Exists(historyFile)
                ? JsonSerializer.Deserialize<Dictionary<string, List<double>>>(File.ReadAllText(historyFile), Options) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    private void WriteHistory(Dictionary<string, List<double>> all)
    {
        var folder = Path.GetDirectoryName(historyFile);
        if (!string.IsNullOrEmpty(folder))
        {
            Directory.CreateDirectory(folder);
        }

        var temp = historyFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(all, Options));
        File.Move(temp, historyFile, overwrite: true);
    }
}
