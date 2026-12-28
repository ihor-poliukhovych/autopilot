using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// A program is started through <c>ProcessStarter</c> (or <c>ProcessRunner</c>), so a change to how programs start is made
/// in one place. A direct <c>Process.Start</c> or <c>new Process</c> in a file under src/ fails here and names the file.
/// The files in <see cref="Exceptions"/> are left out, each with its reason; the list only shrinks: a listed file that no
/// longer starts a process directly fails the second test until it is removed.
/// </summary>
[Trait("Category", "Convention")]
public sealed partial class ProcessStartConventionTests
{
    private static readonly Dictionary<string, string> Exceptions = new(StringComparer.Ordinal)
    {
        ["src/Autopilot.Core/Process/ProcessStarter.cs"] = "The starter itself.",
        ["src/Autopilot.Core/Process/ProcessRunner.cs"] = "Runs a program with timeout, redirection, encoding and environment of its own; it is the other sanctioned way to start one.",
        ["src/Autopilot.ClaudeCode/ClaudeAuth.cs"] = "Sign-in code (*Auth*.cs); it is not changed by the clean-up of start sites.",
    };

    [GeneratedRegex(@"\b(?:SysProcess|Process)\s*\.\s*Start\s*\(|\bnew\s+(?:System\s*\.\s*Diagnostics\s*\.\s*)?Process\s*(?:\(|\{)")]
    private static partial Regex DirectStart();

    [Fact]
    public void No_file_starts_a_process_directly_except_the_listed_ones()
    {
        var root = RepositoryRoot();
        var offenders = SourceFiles(root)
            .Where(f => !Exceptions.ContainsKey(f.Relative) && StartsDirectly(f.Full))
            .Select(f => f.Relative)
            .ToList();

        Assert.True(offenders.Count == 0,
            "These files call Process.Start or new Process directly; start the prepared ProcessStartInfo with "
            + "Autopilot.Core.Process.ProcessStarter.Start instead:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Every_listed_exception_still_starts_a_process_directly_and_has_a_reason()
    {
        var root = RepositoryRoot();
        var stale = Exceptions
            .Where(e => string.IsNullOrWhiteSpace(e.Value)
                || !File.Exists(Path.Combine(root, e.Key))
                || !StartsDirectly(Path.Combine(root, e.Key)))
            .Select(e => e.Key)
            .ToList();

        Assert.True(stale.Count == 0, "Remove these from the exception list, they no longer start a process directly:\n" + string.Join('\n', stale));
    }

    private static bool StartsDirectly(string file) =>
        File.ReadLines(file).Any(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && DirectStart().IsMatch(line));

    private static IEnumerable<(string Full, string Relative)> SourceFiles(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(f => (Full: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
            .Where(f => !f.Relative.Split('/').Any(p => p is "bin" or "obj"));

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (folder.EnumerateFiles("*.sln").Any() || folder.EnumerateFiles("*.slnx").Any())
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No solution file above " + AppContext.BaseDirectory);
    }
}
