using System.Text.RegularExpressions;
using Autopilot.Core.Git;

namespace Autopilot.Core.Pool;

/// <summary>Whether the commits and tests a triage cites for "already done" are on the base branch.</summary>
public sealed record CitedWork(bool Holds, IReadOnlyList<string> Lines);

/// <summary>
/// Autopilot mode (ADR 0207): reads the commit hashes and tests an "already done" triage reason cites, and checks them in
/// git. It holds when at least one commit and one test are cited, every commit is on the base and every test exists there.
/// </summary>
public static class DoneCitation
{
    private static readonly Regex Commit = new(@"(?<![\w./-])(?=[0-9a-f]*\d)(?=[0-9a-f]*[a-f])[0-9a-f]{7,40}(?![\w/-])", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    private static readonly Regex TestFile = new(@"(?<![\w./-])(?:[\w.-]+/)+[\w.-]*[Tt]est[\w.-]*\.[A-Za-z]{1,5}\b|(?<![\w./-])[\w-]*Tests?\.(?:cs|js|ts|py|go|java)\b", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    private static readonly Regex TestName = new(@"(?<![\w/-])[A-Z]\w*Tests(?:\.[A-Z]\w*)?(?![\w/-])", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    public static (IReadOnlyList<string> Commits, IReadOnlyList<string> Files, IReadOnlyList<string> Names) Parse(string text)
    {
        var files = TestFile.Matches(text).Select(m => m.Value).Distinct().ToList();
        var rest = TestFile.Replace(text, " ");
        return ([.. Commit.Matches(rest).Select(m => m.Value).Distinct()], files,
            [.. TestName.Matches(rest).Select(m => m.Value).Where(n => !n.EndsWith(".cs", StringComparison.Ordinal)).Distinct()]);
    }

    public static async Task<CitedWork> CheckAsync(GitClient git, string baseBranch, string text, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        var (commits, files, names) = Parse(text);
        if (commits.Count == 0 || files.Count + names.Count == 0)
        {
            return new CitedWork(false, ["Triage cites no commit and test."]);
        }

        if (await git.TryGetCommitAsync(baseBranch, ct).ConfigureAwait(false) is not { } head)
        {
            return new CitedWork(false, [$"The base branch {baseBranch} does not resolve."]);
        }

        var lines = new List<string>();
        var holds = true;
        void Check(bool found, string yes, string no)
        {
            holds &= found;
            lines.Add(found ? yes : no);
        }

        foreach (var commit in commits)
        {
            var on = await git.TryGetCommitAsync(commit, ct).ConfigureAwait(false) is { } full && await git.IsAncestorAsync(full, head, ct).ConfigureAwait(false);
            Check(on, $"Commit {commit} is on {baseBranch}.", $"Commit {commit} is not on {baseBranch}.");
        }

        var all = await git.ListAllFilesAtAsync(head, ct).ConfigureAwait(false);
        foreach (var file in files)
        {
            var found = all.Any(f => f == file || f.EndsWith("/" + file, StringComparison.Ordinal));
            Check(found, $"Test file {file} exists.", $"Test file {file} is missing.");
        }

        foreach (var name in names)
        {
            var found = true;
            foreach (var word in name.Split('.'))
            {
                found &= (await GitClient.RunAsync(git.RepositoryPath, ["grep", "-q", "-w", "-F", word, head], ct).ConfigureAwait(false)).Succeeded;
            }

            Check(found, $"Test {name} exists.", $"Test {name} is missing.");
        }

        return new CitedWork(holds, lines);
    }
}
