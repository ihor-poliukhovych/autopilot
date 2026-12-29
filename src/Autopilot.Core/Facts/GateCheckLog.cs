namespace Autopilot.Core.Facts;

/// <summary>
/// The result of each check of the merge gate of a run, in <c>gate-checks.txt</c> of the run folder: one line per report,
/// "Check=running" when the check starts, then "Check=passed" or "Check=failed rule,rule" when it ends, the last one of a check
/// wins. The pipeline page reads it while the gate runs : a check shows as running only between its two lines. The checks are the rule families of docs/GATE.md (ADR 0158).
/// </summary>
public static class GateCheckLog
{
    public const string FileName = "gate-checks.txt";
    public const string Builds = "Builds";
    public const string Tests = "Tests pass";
    public const string Scope = "Scope";
    public const string Security = "Security";
    public const string Evidence = "Evidence";

    /// <summary>The names a file written before ADR 0158 used, and the check each one is now.</summary>
    private static readonly Dictionary<string, string> Older = new(StringComparer.Ordinal)
    {
        ["Compile"] = Builds, ["Tests"] = Tests, ["Size"] = Scope, ["Paths"] = Scope,
    };

    /// <summary>A new gate round starts: the results of the round before no longer hold.</summary>
    public static void Reset(string runFolder) => Try(() => File.Delete(Path.Combine(runFolder, FileName)));

    /// <summary>A check starts: the page shows it as running until its result is stored.</summary>
    public static void Start(string runFolder, string check) =>
        Try(() => File.AppendAllText(Path.Combine(runFolder, FileName), $"{check}=running\n"));

    /// <summary>Stores one result; a failed check names the rules that failed.</summary>
    public static void Add(string runFolder, string check, bool passed, IEnumerable<string>? failedRules = null)
    {
        var rules = passed ? string.Empty : string.Join(",", (failedRules ?? []).Distinct(StringComparer.Ordinal));
        var result = passed ? "passed" : rules.Length == 0 ? "failed" : $"failed {rules}";
        Try(() => File.AppendAllText(Path.Combine(runFolder, FileName), $"{check}={result}\n"));
    }

    /// <summary>
    /// Stores what a failed check found, as one more line "Check.detail=text" (newlines become spaces). The readers of the results
    /// skip it, because its word is not passed or failed; a person reading the file sees why the check failed (issue 665).
    /// </summary>
    public static void AddDetail(string runFolder, string check, string detail) =>
        Try(() => File.AppendAllText(Path.Combine(runFolder, FileName), $"{check}.detail={detail.ReplaceLineEndings(" ")}\n"));

    /// <summary>The reported checks; empty when there is no file or it cannot be read.</summary>
    public static IReadOnlyDictionary<string, GateCheckResult> Read(string runFolder)
    {
        var checks = new Dictionary<string, GateCheckResult>(StringComparer.Ordinal);
        Try(() =>
        {
            var path = Path.Combine(runFolder, FileName);
            if (!File.Exists(path))
            {
                return;
            }

            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var older = new Dictionary<string, GateCheckResult>(StringComparer.Ordinal);
            while (reader.ReadLine() is { } line)
            {
                if (line.Split('=', 2) is not [var name, var text])
                {
                    continue;
                }

                var words = text.Split(' ', 2);
                if (words[0] is not ("passed" or "failed"))
                {
                    continue;
                }

                var result = new GateCheckResult(words[0] == "passed", words.Length > 1 ? words[1].Split(',', StringSplitOptions.RemoveEmptyEntries) : []);
                if (Older.ContainsKey(name))
                {
                    older[name] = result;
                }
                else
                {
                    checks[name] = result;
                }
            }

            // Two older checks can be one check now (Size and Paths are Scope): it passed only when both did.
            foreach (var group in older.GroupBy(o => Older[o.Key], o => o.Value))
            {
                checks.TryAdd(group.Key, new GateCheckResult(group.All(r => r.Passed), [.. group.SelectMany(r => r.FailedRules)]));
            }
        });
        return checks;
    }

    /// <summary>
    /// The checks that started and have no result yet, by the last line of each. Null when the file holds no start line (a file of an
    /// older build, or none): the page then takes the first check with no result as the one that runs.
    /// </summary>
    public static IReadOnlySet<string>? ReadRunning(string runFolder)
    {
        HashSet<string>? running = null;
        Try(() =>
        {
            var path = Path.Combine(runFolder, FileName);
            if (!File.Exists(path))
            {
                return;
            }

            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var last = new Dictionary<string, string>(StringComparer.Ordinal);
            var started = false;
            while (reader.ReadLine() is { } line)
            {
                if (line.Split('=', 2) is not [var name, var text])
                {
                    continue;
                }

                var word = text.Split(' ', 2)[0];
                started |= word == "running";
                if (word is "running" or "passed" or "failed")
                {
                    last[Older.GetValueOrDefault(name, name)] = word;
                }
            }

            running = started ? [.. last.Where(c => c.Value == "running").Select(c => c.Key)] : null;
        });
        return running;
    }

    // The page only shows these: a file that cannot be written or read never stops a gate.
    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The file is only for display; a failed write or read never stops the gate. */ }
    }
}

/// <summary>One check of the gate: whether it passed and, when it did not, the rules of docs/GATE.md that failed.</summary>
public sealed record GateCheckResult(bool Passed, IReadOnlyList<string> FailedRules);
