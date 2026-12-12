namespace Autopilot.Core.Facts;

/// <summary>
/// The result of each check of the merge gate of a run, in <c>gate-checks.txt</c> of the run folder: one line per report,
/// "Check=passed" or "Check=failed", the last one of a check wins. The pipeline page reads it while the gate runs (#488).
/// </summary>
public static class GateCheckLog
{
    public const string FileName = "gate-checks.txt";
    public const string Compile = "Compile";
    public const string Tests = "Tests";
    public const string Security = "Security";
    public const string Size = "Size";
    public const string Paths = "Paths";

    /// <summary>A new gate round starts: the results of the round before no longer hold.</summary>
    public static void Reset(string runFolder) => Try(() => File.Delete(Path.Combine(runFolder, FileName)));

    public static void Add(string runFolder, string check, bool passed) =>
        Try(() => File.AppendAllText(Path.Combine(runFolder, FileName), $"{check}={(passed ? "passed" : "failed")}\n"));

    /// <summary>The reported checks; empty when there is no file or it cannot be read.</summary>
    public static IReadOnlyDictionary<string, bool> Read(string runFolder)
    {
        var checks = new Dictionary<string, bool>(StringComparer.Ordinal);
        Try(() =>
        {
            var path = Path.Combine(runFolder, FileName);
            if (!File.Exists(path))
            {
                return;
            }

            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            while (reader.ReadLine() is { } line)
            {
                if (line.Split('=') is [var check, var result] && result is "passed" or "failed")
                {
                    checks[check] = result == "passed";
                }
            }
        });
        return checks;
    }

    // The page only shows these: a file that cannot be written or read never stops a gate.
    private static void Try(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
