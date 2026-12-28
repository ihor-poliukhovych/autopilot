using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Paths;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;

namespace Autopilot.Core.Pool;

/// <summary>
/// Reads from a task's run folder and from git why it failed, and checks claims that a task is already done. Plain
/// code: no model, and nothing in the repository changes (a test run uses its own detached worktree).
/// </summary>
/// <param name="baseBranch">The branch the tasks build on: the pool's integration branch when it has one.</param>
public sealed partial class ParkEvidenceCollector(GitClient git, AutopilotConfig config, Func<string> baseBranch, string worktreeRoot)
{
    private const int MaxFixCommits = 5;
    private const int MaxMessageLines = 15;
    private const int MaxMessageLength = 1200;
    private const string FlakyLine = "flaky, passed when run again alone: ";

    /// <summary>Runs a test command line in a folder. A test replaces it; null runs the shell.</summary>
    public Func<string, string, CancellationToken, Task<ProcessResult>>? RunCommand { get; init; }

    public async Task<ParkEvidence> CollectAsync(string workItemId, string runFolder, CancellationToken ct)
    {
        if (!Directory.Exists(runFolder))
        {
            return ParkEvidence.Empty;
        }

        var rejected = ReadText(Path.Combine(runFolder, "REJECTED.md"));
        var findings = Section(rejected, "## Reviewer findings");
        var log = FailureLog(runFolder, rejected);
        List<string> names = [.. FailedLine().Matches(log).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).Take(GateFactsCollector.MaxRetriedTests)];
        var tests = (await TestFactsAsync(workItemId, runFolder, names, ct).ConfigureAwait(false))
            .Select(t => t with { Message = MessageOf(log, t.Name) })
            .ToList();
        var blocked = await BlockedAsync(workItemId, runFolder, findings, ct).ConfigureAwait(false);
        return new ParkEvidence(tests, findings, blocked, GateSaidHighRisk(runFolder));
    }

    // ---------- failed tests ----------

    // The log the rejection points to: the slice's output file, or the gate's log when the gate's tests failed.
    private static string FailureLog(string runFolder, string rejected)
    {
        var slice = SliceOutput().Match(rejected);
        var log = slice.Success ? ReadText(Path.Combine(runFolder, slice.Groups[1].Value))
            : rejected.Contains("[tests.pass]", StringComparison.Ordinal) ? ReadText(Path.Combine(runFolder, "gate-log.txt"))
            : string.Empty;

        // With a rerun, only what failed again counts: a test that passed alone is not why the run failed.
        var rerun = log.LastIndexOf("running them once more alone:", StringComparison.Ordinal);
        if (rerun >= 0)
        {
            log = log[rerun..];
        }

        return log;
    }

    // The lines under a test's "Failed" line, up to its stack trace or the next test: the assertion a note can quote.
    private static string MessageOf(string log, string testName)
    {
        var first = FailedLine().Matches(log).FirstOrDefault(m => m.Groups[1].Value == testName);
        if (first is null)
        {
            return string.Empty;
        }

        var lines = log[first.Index..].ReplaceLineEndings("\n").TrimStart('\n').Split('\n').Skip(1)
            .TakeWhile(l => !l.TrimStart().StartsWith("Stack Trace:", StringComparison.Ordinal)
                && !l.TrimStart().StartsWith("Failed ", StringComparison.Ordinal) && !l.TrimStart().StartsWith("Passed ", StringComparison.Ordinal))
            .Where(l => l.Trim().Length > 0 && l.Trim() != "Error Message:")
            .Take(MaxMessageLines);
        var text = string.Join('\n', lines);
        return text.Length <= MaxMessageLength ? text : text[..MaxMessageLength] + "...";
    }

    private async Task<IReadOnlyList<FailedTestFact>> TestFactsAsync(string workItemId, string runFolder, List<string> names, CancellationToken ct)
    {
        if (names.Count == 0)
        {
            return [];
        }

        var head = (await ReadBaseAsync(workItemId, ct).ConfigureAwait(false))?.Commit;
        var failedBase = BaseCommit(runFolder);
        var changed = failedBase is null ? null : await ChangedOnTaskBranchAsync(workItemId, failedBase, ct).ConfigureAwait(false);
        var files = head is null ? [] : await FilesAtAsync(head, ct).ConfigureAwait(false);
        var branchFiles = await FilesAtAsync("refs/heads/" + await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        var flaky = FlakyElsewhere(runFolder);

        var facts = new List<FailedTestFact>();
        foreach (var name in names)
        {
            var testFiles = TestFiles(name, files).Union(TestFiles(name, branchFiles), StringComparer.Ordinal).ToList();
            // Unknown counts as the task's own: without the branch or the file nothing speaks for the base.
            var own = changed is null || testFiles.Count == 0 || testFiles.Any(changed.Contains);
            IReadOnlyList<FixCommit> later = [];
            if (head is not null && failedBase is not null && testFiles.Count > 0)
            {
                var log = await GitClient.RunAsync(git.RepositoryPath,
                    ["log", "--no-merges", $"--max-count={MaxFixCommits}", "--format=%H%x09%s", $"{failedBase}..{head}", "--", .. testFiles], ct).ConfigureAwait(false);
                if (log.Succeeded)
                {
                    later = [.. Lines(log.StandardOutput).Select(l => l.Split('\t', 2)).Where(p => p.Length == 2).Select(p => new FixCommit(p[0], p[1]))];
                }
            }

            facts.Add(new FailedTestFact(name, own, later, flaky.GetValueOrDefault(name)));
        }

        return facts;
    }

    // By test name: the runs of other tasks that logged it as flaky.
    private static Dictionary<string, int> FlakyElsewhere(string runFolder)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var runs = Path.GetDirectoryName(Path.GetFullPath(runFolder));
        if (runs is null || !Directory.Exists(runs))
        {
            return counts;
        }

        foreach (var other in Directory.EnumerateDirectories(runs))
        {
            if (string.Equals(Path.GetFullPath(other), Path.GetFullPath(runFolder), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Directory.EnumerateFiles(other, "*.txt").Where(f => f.EndsWith("gate-log.txt", StringComparison.Ordinal) || f.EndsWith("-flaky.txt", StringComparison.Ordinal)))
            {
                foreach (var line in Lines(ReadText(file)))
                {
                    var at = line.IndexOf(FlakyLine, StringComparison.Ordinal);
                    if (at >= 0)
                    {
                        seen.UnionWith(line[(at + FlakyLine.Length)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    }
                }
            }

            foreach (var name in seen)
            {
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }
        }

        return counts;
    }

    // The files of the class a test name points to: Namespace.Class.Method.
    private static IEnumerable<string> TestFiles(string testName, IReadOnlyList<string> files)
    {
        var parts = testName.Split('.');
        if (parts.Length < 2)
        {
            return [];
        }

        var type = parts[^2].Split('+')[0];
        return files.Where(f =>
        {
            var file = f[(f.LastIndexOf('/') + 1)..];
            return file.Equals(type + ".cs", StringComparison.Ordinal)
                || (file.StartsWith(type + ".", StringComparison.Ordinal) && file.EndsWith(".cs", StringComparison.Ordinal));
        });
    }

    // ---------- files the agents cannot write ----------

    // A file counts only when the last implementer answer names it, and a refused write or the review points to it too.
    // So a path an agent tried once in passing is not reported, and neither is one the review only mentions.
    private async Task<IReadOnlyList<BlockedFile>> BlockedAsync(string workItemId, string runFolder, IReadOnlyList<string> findings, CancellationToken ct)
    {
        var implementers = Directory.EnumerateDirectories(runFolder, "*-implementer")
            .OrderBy(d => int.TryParse(Path.GetFileName(d).Split('-')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0)
            .ToList();
        if (implementers.Count == 0)
        {
            return [];
        }

        var answer = LastAnswer(Path.Combine(implementers[^1], "claude-stdout.json"));
        if (answer.Length == 0)
        {
            return [];
        }

        var writes = new HashSet<string>(StringComparer.Ordinal);
        var deletes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in implementers)
        {
            foreach (var line in Lines(ReadText(Path.Combine(folder, "hook-log.jsonl"))))
            {
                var reason = DenyReason(line);
                if (reason is null)
                {
                    continue;
                }

                if (DeniedWrite().Match(reason) is { Success: true } write)
                {
                    writes.Add(write.Groups[1].Value);
                }
                else if (DeniedDelete().Match(reason) is { Success: true } delete)
                {
                    deletes.Add(delete.Groups[1].Value.Replace('\\', '/'));
                }
            }
        }

        var branch = "refs/heads/" + await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false);
        var branchFiles = await FilesAtAsync(branch, ct).ConfigureAwait(false);
        var head = (await ReadBaseAsync(workItemId, ct).ConfigureAwait(false))?.Commit;
        var known = branchFiles.Count > 0 ? branchFiles : head is null ? [] : await FilesAtAsync(head, ct).ConfigureAwait(false);
        var failedBase = BaseCommit(runFolder);
        var changed = failedBase is null ? null : await ChangedOnTaskBranchAsync(workItemId, failedBase, ct).ConfigureAwait(false);

        foreach (var finding in findings)
        {
            foreach (Match match in PathToken().Matches(finding))
            {
                var path = match.Value;
                // A bare name counts only for a file at the root: reviews also shorten the name of a file in a
                // folder, one that may not exist yet. A new root file the agents tried to write is in the hook log.
                if (known.Contains(path, StringComparer.Ordinal))
                {
                    writes.Add(path);
                }
            }
        }

        var blocked = writes
            .Where(p => !CanWrite(p) && Names(answer, p) && changed?.Contains(p) != true)
            .Order(StringComparer.Ordinal)
            .Select(p => new BlockedFile(p))
            .ToList();
        if (!CanDelete())
        {
            blocked.AddRange(deletes
                .Where(p => known.Contains(p, StringComparer.Ordinal) && Names(answer, p))
                .Order(StringComparer.Ordinal)
                .Select(p => new BlockedFile(p, true)));
        }

        return blocked;
    }

    /// <summary>The same two rules as the tool hook of the implementer: not protected, and inside the writable paths.</summary>
    private bool CanWrite(string path)
    {
        var protectedPaths = MergeGate.ProtectedPaths.Concat(config.RiskPaths).Concat(ContextPaths.ProtectedPatterns(config.Context)).ToList();
        return !GlobMatcher.IsMatch(path, protectedPaths) && GlobMatcher.IsMatch(path, config.WritablePaths);
    }

    private bool CanDelete() => config.Roles.Implementer.AllowedCommands.Any(c =>
        c.Equals("rm", StringComparison.Ordinal) || c.StartsWith("rm ", StringComparison.Ordinal) || c.StartsWith("git rm", StringComparison.Ordinal));

    private static bool Names(string answer, string path) =>
        answer.Contains(path[(path.LastIndexOf('/') + 1)..], StringComparison.Ordinal);

    private static string LastAnswer(string file)
    {
        try
        {
            using var json = JsonDocument.Parse(ReadText(file));
            var root = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement[json.RootElement.GetArrayLength() - 1] : json.RootElement;
            var text = string.Empty;
            foreach (var name in new[] { "result", "structured_output" })
            {
                if (root.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null)
                {
                    text += value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
                }
            }

            return text;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IndexOutOfRangeException)
        {
            return string.Empty;
        }
    }

    private static string? DenyReason(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            return json.RootElement.TryGetProperty("decision", out var decision) && decision.GetString() == "deny"
                && json.RootElement.TryGetProperty("reason", out var reason) ? reason.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    // ---------- already done ----------

    /// <summary>
    /// Checks the master's proof on the base branch: every criterion has a claim that it is met, the file and line
    /// exist, the named test exists, and all named tests pass in a checkout of that branch.
    /// </summary>
    public async Task<DoneProof> ProveDoneAsync(string workItemId, IReadOnlyList<string> criteria, DoneCheck check, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(criteria);
        ArgumentNullException.ThrowIfNull(check);
        if (criteria.Count == 0)
        {
            return new DoneProof(false, ["Triage gave no acceptance criteria, so nothing could be checked."]);
        }

        var read = await ReadBaseAsync(workItemId, ct).ConfigureAwait(false);
        if (read is null)
        {
            return new DoneProof(false, [$"The branch {baseBranch()} was not found."]);
        }

        var head = read.Commit;

        var files = await FilesAtAsync(head, ct).ConfigureAwait(false);
        var lines = new List<string>();
        var tests = new List<string>();
        var proven = true;
        for (var i = 0; i < criteria.Count; i++)
        {
            var claim = check.Claims.FirstOrDefault(c => c.Criterion == i + 1);
            var problem = claim is null ? "no proof was given"
                : !claim.Met ? "not met" + (claim.Note.Length > 0 ? $": {ParkReviewGuard.OneLine(claim.Note)}" : string.Empty)
                : await ProblemOfAsync(head, files, claim, ct).ConfigureAwait(false);
            var criterion = ParkReviewGuard.OneLine(criteria[i]);
            if (problem is null)
            {
                tests.Add(claim!.Test);
                lines.Add($"Met: {criterion} ({claim.File}:{claim.Line}, test {claim.Test})");
            }
            else
            {
                proven = false;
                lines.Add($"Not proven: {criterion} ({problem})");
            }
        }

        if (!proven)
        {
            return new DoneProof(false, lines, read.Description);
        }

        var failure = await RunTestsAsync(workItemId, head, [.. tests.Distinct(StringComparer.Ordinal)], ct).ConfigureAwait(false);
        lines.Add(failure ?? $"The named tests passed on {read.Description}.");
        return new DoneProof(failure is null, lines, read.Description);
    }

    /// <summary>The commit a proof reads: the ref it came from and its hash.</summary>
    public sealed record BaseRead(string Commit, string Ref)
    {
        /// <summary>For example "origin/main at 1a2b3c4d".</summary>
        public string Description => $"{Ref} at {Commit[..Math.Min(8, Commit.Length)]}";
    }

    /// <summary>Reads triage's stored base commit of a task; a test or the pool sets it. Null: nothing stored.</summary>
    public Func<string, CancellationToken, Task<string?>>? TriageBaseCommit { get; init; }

    /// <summary>
    /// The one commit the master reads, the proof checks and the failure facts use: the rule of triage
    /// (<see cref="GitClient.ResolveBaseAsync"/>, the remote branch when the local one is only behind). When triage stored the
    /// commit it read and the resolved base is an ancestor of it, the stored commit is used, never an older one.
    /// </summary>
    public async Task<BaseRead?> ReadBaseAsync(string workItemId, CancellationToken ct)
    {
        var resolved = await git.ResolveBaseAsync(baseBranch(), config.Remote, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        var commit = resolved.Branch.Commit;
        var name = resolved.Branch.ShortRef;
        var stored = TriageBaseCommit is null ? null : await TriageBaseCommit(workItemId, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(stored) && stored != commit
            && await git.TryGetCommitAsync(stored, ct).ConfigureAwait(false) is { } full && full != commit
            && await git.IsAncestorAsync(commit, full, ct).ConfigureAwait(false))
        {
            return new BaseRead(full, "the commit triage read");
        }

        return new BaseRead(commit, name);
    }

    private async Task<string?> ProblemOfAsync(string head, IReadOnlyList<string> files, DoneClaim claim, CancellationToken ct)
    {
        var path = claim.File.Replace('\\', '/').TrimStart('/');
        if (!files.Contains(path, StringComparer.Ordinal))
        {
            return $"the file {ParkReviewGuard.OneLine(claim.File)} is not in the branch";
        }

        var length = (await git.ReadFileAtAsync(head, path, ct).ConfigureAwait(false)).Split('\n').Length;
        if (claim.Line < 1 || claim.Line > length)
        {
            return $"{path} has no line {claim.Line}";
        }

        // The name goes into a command line, so only the characters of a .NET name are accepted.
        if (!TestName().IsMatch(claim.Test))
        {
            return "no test with a full name was given";
        }

        var method = claim.Test[(claim.Test.LastIndexOf('.') + 1)..];
        foreach (var file in TestFiles(claim.Test, files))
        {
            if ((await git.ReadFileAtAsync(head, file, ct).ConfigureAwait(false)).Contains(" " + method + "(", StringComparison.Ordinal))
            {
                return null;
            }
        }

        return $"the test {claim.Test} was not found";
    }

    private async Task<string?> RunTestsAsync(string workItemId, string head, IReadOnlyList<string> tests, CancellationToken ct)
    {
        var results = Path.Combine(worktreeRoot, GateFactsCollector.InternalName(workItemId, "done-trx-" + Guid.NewGuid().ToString("N")[..8]));
        var path = Path.Combine(worktreeRoot, GateFactsCollector.InternalName(workItemId, "done-" + Guid.NewGuid().ToString("N")[..8]));
        var filtered = TrxTestCounts.RetryCommand(config.Commands.Test, tests);
        var command = filtered is null ? null : TrxTestCounts.WithTrxLogger(filtered, results);
        if (command is null)
        {
            return "The named tests could not be run: the test command is not a dotnet test command.";
        }

        await git.AddDetachedWorktreeAsync(path, head, ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(results);
            var started = DateTime.UtcNow.AddSeconds(-2);
            var run = RunCommand is { } fake
                ? await fake(command, path, ct).ConfigureAwait(false)
                : await ShellRunner.RunAsync(command, path, config.Gate.CommandTimeout(), GateFactsCollector.CommandEnvironment, ct, config.PassEnvironment).ConfigureAwait(false);
            var counts = TrxTestCounts.Read(results, started);
            return run.Succeeded && counts.Total >= tests.Count && counts.Failed == 0 && counts.Skipped == 0
                ? null
                : $"The named tests did not all run and pass ({counts.Total} run, {counts.Failed} failed, {counts.Skipped} skipped).";
        }
        finally
        {
            await git.RemoveWorktreeAsync(path, CancellationToken.None).ConfigureAwait(false);
            if (Directory.Exists(results))
            {
                Directory.Delete(results, recursive: true);
            }
        }
    }

    // ---------- reading ----------

    private static string? BaseCommit(string runFolder)
    {
        var parts = ReadText(Path.Combine(runFolder, AutopilotPipeline.BaseFileName)).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 2 && Hash().IsMatch(parts[1]) ? parts[1] : null;
    }

    private async Task<HashSet<string>?> ChangedOnTaskBranchAsync(string workItemId, string failedBase, CancellationToken ct)
    {
        var branch = "refs/heads/" + await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false);
        var diff = await GitClient.RunAsync(git.RepositoryPath, ["diff", "--name-only", "--no-renames", $"{failedBase}...{branch}"], ct).ConfigureAwait(false);
        return diff.Succeeded ? Lines(diff.StandardOutput).ToHashSet(StringComparer.Ordinal) : null;
    }

    private async Task<IReadOnlyList<string>> FilesAtAsync(string revision, CancellationToken ct)
    {
        var list = await GitClient.RunAsync(git.RepositoryPath, ["ls-tree", "-r", "--name-only", revision], ct).ConfigureAwait(false);
        return list.Succeeded ? [.. Lines(list.StandardOutput)] : [];
    }

    private static bool GateSaidHighRisk(string runFolder)
    {
        try
        {
            using var json = JsonDocument.Parse(ReadText(Path.Combine(runFolder, GateReport.FileName)));
            return json.RootElement.TryGetProperty("highRisk", out var risk) && risk.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> Section(string markdown, string heading)
    {
        var lines = Lines(markdown).ToList();
        var at = lines.FindIndex(l => l == heading);
        return at < 0 ? [] : [.. lines.Skip(at + 1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal))
            .Where(l => l.StartsWith("- ", StringComparison.Ordinal)).Select(l => l[2..])];
    }

    private static IEnumerable<string> Lines(string text) =>
        text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string ReadText(string file)
    {
        try
        {
            return File.Exists(file) ? File.ReadAllText(file) : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    [GeneratedRegex(@"output in (slice-\d+-test\.txt)")]
    private static partial Regex SliceOutput();

    [GeneratedRegex(@"^\s+Failed ([A-Za-z_][\w.+`]*)(?:\(.*\))? \[", RegexOptions.Multiline)]
    private static partial Regex FailedLine();

    [GeneratedRegex(@"^'(.+)' is (?:outside the writable paths|protected and cannot be written)$")]
    private static partial Regex DeniedWrite();

    [GeneratedRegex(@"^shell command '(?:git )?rm (?:-\S+ )*([^-'\s][^'\s]*)' is not on the allowed list(?: \(.*)?$")]
    private static partial Regex DeniedDelete();

    // A file name with a known ending, with or without folders.
    [GeneratedRegex(@"(?<![\w./-])(?:[\w.-]+/)*[\w.-]*[\w-]\.(?:md|cs|js|json|css|html|yml|yaml|xml|props|targets|csproj|slnx|sln|ps1|sh|txt)(?![\w/])")]
    private static partial Regex PathToken();

    [GeneratedRegex(@"^[A-Za-z_]\w*(?:[.+][A-Za-z_]\w*)+$")]
    private static partial Regex TestName();

    [GeneratedRegex(@"^[0-9a-fA-F]{7,64}$")]
    private static partial Regex Hash();
}
