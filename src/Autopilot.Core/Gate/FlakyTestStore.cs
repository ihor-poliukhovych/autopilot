using System.Text.Json;

namespace Autopilot.Core.Gate;

/// <summary>One gate run that passed only because tests passed on a rerun (ADR 0189): the task and the tests.</summary>
public sealed record FlakyRunEntry(string TaskId, IReadOnlyList<string> Tests, DateTimeOffset At);

/// <summary>How often one test passed only on a rerun, and the fix task filed for it (empty while none is).</summary>
public sealed record FlakyTestCount(int Count, string? FixTaskId);

/// <summary>The content of <c>flaky-tests.json</c>.</summary>
public sealed record FlakyTestData(Dictionary<string, FlakyTestCount> Tests, List<FlakyRunEntry> Runs);

/// <summary>
/// Flaky passes of the gate (ADR 0161 and ADR 0189), kept in <c>flaky-tests.json</c> in the project folder of the workspace:
/// the count of runs per test name, the fix task filed for a test, and the latest flaky run of each task for the Inbox.
/// </summary>
public sealed class FlakyTestStore(string folder)
{
    public const string FileName = "flaky-tests.json";

    /// <summary>How many runs one test passes only on a rerun before a task to fix it is filed.</summary>
    public const int Threshold = 3;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly Lock Gate = new();

    private string PathOfFile => Path.Combine(folder, FileName);

    /// <summary>
    /// Counts one run for each test (a name once per run), keeps the run for the Inbox and files a fix task for every test that
    /// reached <see cref="Threshold"/> and has no open one. <paramref name="isOpen"/> says whether a filed task is still open;
    /// <paramref name="file"/> files the task for a test and returns its id. Returns the tests a task was filed for.
    /// </summary>
    public IReadOnlyList<string> Record(IReadOnlyList<string> tests, string taskId, DateTimeOffset now, Func<string, bool> isOpen, Func<string, string?> file)
    {
        ArgumentNullException.ThrowIfNull(tests);
        ArgumentNullException.ThrowIfNull(isOpen);
        ArgumentNullException.ThrowIfNull(file);
        var names = tests.Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            return [];
        }

        lock (Gate)
        {
            var data = Read();
            var filed = new List<string>();
            foreach (var name in names)
            {
                var current = data.Tests.GetValueOrDefault(name) ?? new FlakyTestCount(0, null);
                current = current with { Count = current.Count + 1 };
                if (current.Count >= Threshold && (current.FixTaskId is null || !isOpen(current.FixTaskId)) && file(name) is { } id)
                {
                    current = current with { FixTaskId = id };
                    filed.Add(name);
                }

                data.Tests[name] = current;
            }

            data.Runs.RemoveAll(r => string.Equals(r.TaskId, taskId, StringComparison.Ordinal));
            data.Runs.Add(new FlakyRunEntry(taskId, names, now));
            Write(data);
            return filed;
        }
    }

    /// <summary>The latest flaky run of each task, oldest first.</summary>
    public IReadOnlyList<FlakyRunEntry> Runs()
    {
        lock (Gate)
        {
            return [.. Read().Runs.OrderBy(r => r.At)];
        }
    }

    /// <summary>The count of runs of one test.</summary>
    public int CountOf(string test)
    {
        lock (Gate)
        {
            return Read().Tests.GetValueOrDefault(test)?.Count ?? 0;
        }
    }

    private FlakyTestData Read()
    {
        try
        {
            var read = File.Exists(PathOfFile) ? JsonSerializer.Deserialize<FlakyTestData>(File.ReadAllText(PathOfFile), Options) : null;
            return new FlakyTestData(new Dictionary<string, FlakyTestCount>(read?.Tests ?? [], StringComparer.Ordinal), read?.Runs ?? []);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new FlakyTestData(new Dictionary<string, FlakyTestCount>(StringComparer.Ordinal), []);
        }
    }

    private void Write(FlakyTestData data)
    {
        Directory.CreateDirectory(folder);
        var temp = PathOfFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(data, Options));
        File.Move(temp, PathOfFile, overwrite: true);
    }
}
