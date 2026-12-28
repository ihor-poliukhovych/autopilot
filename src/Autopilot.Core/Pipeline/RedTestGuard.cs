using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The red test files as they were when the red-test step ended: path (relative to the worktree, with '/') to content.
/// The green step compares the files with this snapshot, so the implementer cannot make a test pass by weakening it.
/// </summary>
public sealed class RedTestSnapshot
{
    private readonly Dictionary<string, string> _files;

    public RedTestSnapshot(IEnumerable<KeyValuePair<string, string>> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        // A file read from git keeps its UTF-8 byte order mark; File.ReadAllText drops it. Without the mark the two compare equal.
        _files = files.ToDictionary(f => Normalize(f.Key), f => WithoutByteOrderMark(f.Value), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<string> Paths => _files.Keys;

    public int Count => _files.Count;

    public string ContentOf(string path) => _files[Normalize(path)];

    /// <summary>SHA-256 of the content as <see cref="Comparable"/> gives it, as hex.</summary>
    public string HashOf(string path) => Hash(ContentOf(path));

    /// <summary>Reads the given files of a worktree. A path that does not exist is left out.</summary>
    public static RedTestSnapshot Take(string worktree, IEnumerable<string> paths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worktree);
        ArgumentNullException.ThrowIfNull(paths);
        var files = new List<KeyValuePair<string, string>>();
        foreach (var path in paths)
        {
            var full = Path.Combine(worktree, path);
            if (File.Exists(full))
            {
                files.Add(new(path, File.ReadAllText(full)));
            }
        }

        return new RedTestSnapshot(files);
    }

    /// <summary>The file in the run folder where the red-test step leaves the snapshot for the green step.</summary>
    public const string FileName = "red-tests.json";

    public async Task SaveAsync(string runFolder, CancellationToken ct)
    {
        Directory.CreateDirectory(runFolder);
        await File.WriteAllTextAsync(Path.Combine(runFolder, FileName), System.Text.Json.JsonSerializer.Serialize(_files), ct).ConfigureAwait(false);
    }

    /// <summary>The snapshot saved in the run folder, or null when there is none or it cannot be read.</summary>
    public static async Task<RedTestSnapshot?> LoadAsync(string runFolder, CancellationToken ct)
    {
        var path = Path.Combine(runFolder, FileName);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var files = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            return files is null ? null : new RedTestSnapshot(files);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    internal static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Comparable(content))));

    // Text as the guard compares it: no byte order mark, LF line endings, no trailing line breaks. git output is read line
    // by line and always ends with a line break, so a file without one at its end would otherwise count as changed.
    internal static string Comparable(string content) =>
        WithoutByteOrderMark(content).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');

    /// <summary>
    /// False for content that git output cannot carry as text: a NUL character means a binary or UTF-16 file, which was
    /// read as UTF-8 and cannot be compared with the file on disk. Such files are left out, as binary files are.
    /// </summary>
    public static bool IsComparableText(string content) => !content.Contains('\0', StringComparison.Ordinal);

    internal static string WithoutByteOrderMark(string content) => content.Length > 0 && content[0] == '\uFEFF' ? content[1..] : content;

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');
}

/// <summary>What the comparison of the red tests found. <see cref="Passed"/> when there is no violation.</summary>
public sealed record RedTestCheck(IReadOnlyList<GateFinding> Findings, IReadOnlyList<string> SetupChanges)
{
    /// <summary>The changed assertions behind the <c>existingtest.loosened</c> findings: file, old line, new line (ADR 0203).</summary>
    public IReadOnlyList<AssertionChange> Changes { get; init; } = [];

    /// <summary>
    /// The findings a person's approval of <see cref="Changes"/> covers: changed and removed assertions of existing tests.
    /// Every other finding rejects the change (ADR 0285).
    /// </summary>
    public IReadOnlyList<GateFinding> Approvable { get; init; } = [];

    /// <summary>The findings no approval covers.</summary>
    public IEnumerable<GateFinding> Unapprovable => Findings.Where(f => !Approvable.Contains(f));

    /// <summary>The files of <see cref="Changes"/> that lost assertions: the task text cannot approve them.</summary>
    public IReadOnlySet<string> LostAssertions { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public bool Passed => Findings.Count == 0;
}

/// <summary>
/// Compares the red test files of a worktree with their red version. A deleted file, a removed test method or
/// assertion, a skip or ignore attribute that was not there, or an assertion that changed (a different expected
/// value, a weaker check) is a violation. An assertion is the whole statement, or a call of a method of the same file
/// that asserts (<see cref="AssertionStatements"/>). Any other change is a setup or compile fix: it is allowed only when the
/// implementer named the file in its doubts.
/// </summary>
public static partial class RedTestGuard
{
    public const string DeletedRule = "redtest.deleted";
    public const string RemovedRule = "redtest.removed";
    public const string SkippedRule = "redtest.skipped";
    public const string LoosenedRule = "redtest.loosened";
    public const string UnreportedRule = "redtest.unreported";
    public const string ExistingDeletedRule = "existingtest.deleted";
    public const string ExistingRemovedRule = "existingtest.removed";
    public const string ExistingSkippedRule = "existingtest.skipped";
    public const string ExistingLoosenedRule = "existingtest.loosened";
    public const string ExistingUnreportedRule = "existingtest.unreported";

    // Moq: ".VerifyAll()", ".VerifyNoOtherCalls()", ".VerifySet(", ".VerifyGet(" and ".Verify(" with a lambda as its first argument
    // (or an open bracket at the end of the line). A ".Verify(token)" of production code has no lambda: it is an action (ADR 0303).
    // NSubstitute: ".Received(", ".DidNotReceive(" and their WithAnyArgs forms, and "Received.InOrder(".
    [GeneratedRegex(@"\b(Assert\w*|Assume|Verify\w*)\s*\.|\bassert\w*\s*[\.(]|\bexpect\s*\(|\.Should\w*\s*[\.(]|\bShould\w*\s*\(|\bThrows\w*\s*[<(]|^\s*assert\s|\.Verify(All|NoOtherCalls|Set|Get)\s*[(<]|\.Verify\s*(<[^()]*>)?\s*\(\s*(\(\s*\w*(\s*,\s*\w+)*\s*\)\s*=>|\w+\s*=>|async\s|$)|\.(Received|DidNotReceive)(WithAnyArgs)?\s*[(<]|\bReceived\s*\.\s*InOrder\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex AssertionPattern();

    [GeneratedRegex(@"^\s*\[\s*(Fact|Theory|Test|TestMethod|TestCase|DataTestMethod)\b|^\s*@(Test|ParameterizedTest)\b|^\s*(it|test)\s*\(|^\s*(async\s+)?def\s+test_", RegexOptions.CultureInvariant)]
    private static partial Regex TestMarkerPattern();

    [GeneratedRegex(@"\bSkip\s*=|\[\s*Ignore\b|\[\s*Explicit\b|\b(xit|xtest|xdescribe)\s*\(|\b(it|test|describe)\.(skip|todo)\s*\(|@Disabled\b|@pytest\.mark\.skip|@unittest\.skip", RegexOptions.CultureInvariant)]
    private static partial Regex SkipPattern();

    /// <param name="snapshot">The red files as they were after step 2.</param>
    /// <param name="worktree">The worktree after the implementer ran.</param>
    /// <param name="doubts">The implementer's doubts; a setup fix must be named there.</param>
    /// <param name="baseFiles">The test files at the base commit. A red file that is also here is protected per test method: only
    /// the methods the red-test step added (ADR 0246); the older ones follow <see cref="CheckExisting"/>. A file not here is protected whole.</param>
    public static RedTestCheck Check(RedTestSnapshot snapshot, string worktree, IReadOnlyList<string> doubts, RedTestSnapshot? baseFiles = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktree);
        ArgumentNullException.ThrowIfNull(doubts);
        var findings = new List<GateFinding>();
        var setup = new List<string>();
        var projects = new ProjectHelpers();
        foreach (var path in snapshot.Paths.Order(StringComparer.Ordinal))
        {
            var full = Path.Combine(worktree, path);
            if (!File.Exists(full))
            {
                findings.Add(new GateFinding(DeletedRule, $"The red test file {path} was deleted."));
                continue;
            }

            var now = File.ReadAllText(full);
            var before = snapshot.ContentOf(path);
            if (baseFiles is not null && baseFiles.Paths.Contains(path.Replace('\\', '/').TrimStart('/'), StringComparer.OrdinalIgnoreCase))
            {
                var baseKeys = Blocks(baseFiles.ContentOf(path)).Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
                var addedKeys = Blocks(before).Select(b => b.Key).Where(k => !baseKeys.Contains(k)).ToHashSet(StringComparer.Ordinal);
                // The red step added no test method (it changed older ones): the whole file stays protected.
                if (addedKeys.Count > 0)
                {
                    before = JoinBlocks(before, addedKeys);
                    now = JoinBlocks(now, addedKeys);
                }
            }

            if (RedTestSnapshot.Hash(now) == RedTestSnapshot.Hash(before))
            {
                continue;
            }

            var problems = Compare(path, before, now, foreign: projects.For(worktree, path));
            if (problems.Count > 0)
            {
                findings.AddRange(problems);
                continue;
            }

            setup.Add(path);
            if (!IsReported(path, doubts))
            {
                findings.Add(new GateFinding(UnreportedRule,
                    $"The red test file {path} changed (setup or compile fix) but the implementer did not name it in its doubts."));
            }
        }

        return new RedTestCheck(findings, setup);
    }

    /// <summary>
    /// Compares the test files that existed at the base commit (the red test files left out) with the worktree: a deleted
    /// file, a removed test method or assertion, an added skip marker or a changed assertion is a violation. Any other
    /// change (new tests included) is allowed only when the implementer named the file in its doubts.
    /// </summary>
    public static RedTestCheck CheckExisting(RedTestSnapshot baseFiles, string worktree, IReadOnlyList<string> doubts, RedTestSnapshot? red = null)
    {
        ArgumentNullException.ThrowIfNull(baseFiles);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktree);
        ArgumentNullException.ThrowIfNull(doubts);
        var findings = new List<GateFinding>();
        var setup = new List<string>();
        var changes = new List<AssertionChange>();
        var approvable = new List<GateFinding>();
        var lost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var projects = new ProjectHelpers();
        foreach (var path in baseFiles.Paths.Order(StringComparer.Ordinal))
        {
            var full = Path.Combine(worktree, path);
            if (!File.Exists(full))
            {
                findings.Add(new GateFinding(ExistingDeletedRule,
                    $"The existing test file {path} was deleted. {CannotBeApproved("bring the file back", "delete it")}"));
                continue;
            }

            var now = File.ReadAllText(full);
            var before = baseFiles.ContentOf(path);
            if (red is not null && red.Paths.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                // A red file: only its older test methods are compared here; the red-added ones are protected by Check.
                var oldKeys = Blocks(before).Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
                if (!Blocks(red.ContentOf(path)).Any(b => !oldKeys.Contains(b.Key)))
                {
                    // No method was added: Check protects the whole file.
                    continue;
                }

                // The text before the first test (usings, constants, constructor, mock setup) is compared here too, against the
                // red version, so a change there goes through the existing-test rules and the doubts requirement.
                var preamble = Preamble(red.ContentOf(path));
                before = preamble + "\n" + JoinBlocks(before, oldKeys);
                now = Preamble(now) + "\n" + JoinBlocks(now, oldKeys);
            }

            if (RedTestSnapshot.Hash(now) == RedTestSnapshot.Hash(before))
            {
                continue;
            }

            var listed = changes.Count;
            var problems = Compare(path, before, now, existing: true, changes, approvable, projects.For(worktree, path));
            if (changes.Skip(listed).Any() && approvable.Any(f => f.RuleId == ExistingRemovedRule && problems.Contains(f)))
            {
                lost.Add(path.Replace('\\', '/'));
            }

            if (problems.Count > 0)
            {
                findings.AddRange(problems);
                continue;
            }

            setup.Add(path);
            if (!IsReported(path, doubts))
            {
                findings.Add(new GateFinding(ExistingUnreportedRule,
                    $"The existing test file {path} changed but the implementer did not name it in its doubts."));
            }
        }

        return new RedTestCheck(findings, setup) { Changes = changes, Approvable = approvable, LostAssertions = lost };
    }

    /// <summary>
    /// When the only findings are changed or removed assertions (ADR 0203, 0285), drops those the task text or a person approved from
    /// <paramref name="weakened"/> and returns the changes still open when <paramref name="otherwisePassed"/> (nothing else rejects the
    /// change), so the gate holds the task for a person. Null when there is nothing to hold.
    /// </summary>
    public static IReadOnlyList<AssertionChange>? ApplyApprovals(List<GateFinding> weakened, RedTestCheck check, string taskId, string? taskBody, AssertionApprovalStore? store, bool otherwisePassed)
    {
        ArgumentNullException.ThrowIfNull(weakened);
        ArgumentNullException.ThrowIfNull(check);
        if (weakened.Count == 0 || weakened.Any(f => !check.Approvable.Contains(f)) || check.Changes.Count == 0)
        {
            return null;
        }

        var open = AssertionApprovals.Unapproved(check.Changes, taskId, taskBody, store, check.LostAssertions);
        var openFiles = open.Select(c => c.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        weakened.RemoveAll(f => !openFiles.Any(file => f.Message.StartsWith(file + ":", StringComparison.OrdinalIgnoreCase)));
        return open.Count > 0 && otherwisePassed ? open : null;
    }

    private static List<GateFinding> Compare(string path, string before, string now, bool existing = false, List<AssertionChange>? changes = null, List<GateFinding>? approvable = null, IReadOnlySet<string>? foreign = null)
    {
        var removedRule = existing ? ExistingRemovedRule : RemovedRule;
        var skippedRule = existing ? ExistingSkippedRule : SkippedRule;
        var loosenedRule = existing ? ExistingLoosenedRule : LoosenedRule;
        var noun = existing ? "an existing test" : "a red test";
        var found = new List<GateFinding>();
        var oldLines = Lines(before);
        var newLines = Lines(now);

        var oldTests = oldLines.Count(l => TestMarkerPattern().IsMatch(l));
        var newTests = newLines.Count(l => TestMarkerPattern().IsMatch(l));
        if (newTests < oldTests)
        {
            found.Add(new GateFinding(removedRule, $"{path}: {oldTests - newTests} test method(s) were removed."
                + (existing ? " " + CannotBeApproved("keep the test method(s)", "remove them") : string.Empty)));
        }

        var oldSkips = oldLines.Count(l => SkipPattern().IsMatch(l));
        var newSkips = newLines.Count(l => SkipPattern().IsMatch(l));
        if (newSkips > oldSkips)
        {
            found.Add(new GateFinding(skippedRule, $"{path}: a skip or ignore marker was added to {noun}."
                + (existing ? " " + CannotBeApproved("take the marker out", "add it") : string.Empty)));
        }

        // The helpers of both versions, so that a call counts the same on both sides.
        var helpers = AssertionStatements.Helpers(before, path, AssertionPattern(), foreign);
        helpers.UnionWith(AssertionStatements.Helpers(now, path, AssertionPattern(), foreign));
        var oldAsserts = AssertionStatements.Of(before, path, AssertionPattern(), helpers).Select(a => a.Assertion).ToList();
        var newAsserts = AssertionStatements.Of(now, path, AssertionPattern(), helpers).Select(a => a.Assertion).ToList();
        // Removed counts by the assertion lines and, with the helper calls, by the statements: neither may hide the other.
        var removed = Math.Max(
            oldLines.Count(l => AssertionPattern().IsMatch(l)) - newLines.Count(l => AssertionPattern().IsMatch(l)),
            oldAsserts.Count - newAsserts.Count);
        var remaining = newAsserts.GroupBy(l => l).ToDictionary(g => g.Key, g => g.Count());
        var missing = new List<AssertionStatements.Assertion>();
        foreach (var line in oldAsserts)
        {
            if (remaining.TryGetValue(line, out var left) && left > 0)
            {
                remaining[line] = left - 1;
            }
            else
            {
                missing.Add(line);
            }
        }

        GateFinding? finding = removed > 0
            ? new GateFinding(removedRule, $"{path}: {removed} assertion(s) were removed.")
            : missing.Count > 0
                ? new GateFinding(loosenedRule, $"{path}: an assertion was loosened or changed: `{missing[0].Text}`.")
                : null;
        if (finding is not null)
        {
            found.Add(finding);
            // A person can approve what can be listed: every removed assertion must be among the lines that are gone.
            if (changes is not null && missing.Count > 0 && missing.Count >= removed)
            {
                approvable?.Add(finding);
                ListChanges(path, before, now, helpers, changes);
            }
        }

        return found;
    }

    // The lines each test method lost, each paired in order with a line that method gained. Compared per method, so that a line
    // is listed under the test that lost it, whatever another test holds (ADR 0285).
    private static void ListChanges(string path, string before, string now, IReadOnlySet<string> helpers, List<AssertionChange> changes)
    {
        var file = path.Replace('\\', '/');
        var old = AssertionStatements.Owned(before, path, AssertionPattern(), helpers);
        var methods = AssertionStatements.Methods(before, path);
        var after = AssertionStatements.Methods(now, path);
        var renamed = SameTests(methods, after);
        AssertionStatements.Owner? Known(AssertionStatements.Owner? owner) =>
            owner is not null && renamed.TryGetValue(owner.Id, out var id) ? owner with { Id = id } : owner;
        var current = AssertionStatements.Owned(now, path, AssertionPattern(), helpers).Select(a => (Owner: Known(a.Owner), a.Assertion)).ToList();
        var kept = current.GroupBy(a => (a.Owner?.Id, a.Assertion)).ToDictionary(g => g.Key, g => g.Count());
        var lost = old.Where(a =>
        {
            var key = (a.Owner?.Id, a.Assertion);
            if (kept.TryGetValue(key, out var left) && left > 0)
            {
                kept[key] = left - 1;
                return false;
            }

            return true;
        }).ToList();
        var gained = current.Where(a =>
        {
            var key = (a.Owner?.Id, a.Assertion);
            if (kept.TryGetValue(key, out var left) && left > 0)
            {
                kept[key] = left - 1;
                return true;
            }

            return false;
        }).GroupBy(a => a.Owner?.Id ?? string.Empty).ToDictionary(g => g.Key, g => new Queue<string>(g.Select(a => a.Assertion.Text)), StringComparer.Ordinal);

        var labels = methods.GroupBy(m => m.Label ?? string.Empty, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        string Qualified(AssertionStatements.Owner owner) =>
            labels.Contains(owner.Label ?? string.Empty) && owner.Container.Length > 0 ? $"{owner.Container} > {owner.Label}" : owner.Label ?? string.Empty;
        var names = methods.Where(m => m.Label is not null).GroupBy(Qualified, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var shared = methods.GroupBy(m => m.Id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        // A name two tests would share is left out, and so is the name of a test whose lines cannot be told from another's.
        string? Name(AssertionStatements.Owner owner) =>
            owner.Label is not null && !shared.Contains(owner.Id) && names.Contains(Qualified(owner)) ? Qualified(owner) : null;
        // Without a name, an approval is bound to this very change of the file, so that it cannot pass for another test.
        var state = RedTestSnapshot.Hash(before + "\0" + now);
        var tests = Blocks(before).Select(b => b.Key).ToHashSet(StringComparer.Ordinal);
        var present = after.Select(m => Known(m)!.Id).ToHashSet(StringComparer.Ordinal);
        var gone = methods.Where(m => tests.Contains(m.Signature) && !present.Contains(m.Id)).ToList();
        foreach (var (owner, assertion) in lost)
        {
            var next = gained.TryGetValue(owner?.Id ?? string.Empty, out var queue) && queue.Count > 0 ? queue.Dequeue() : string.Empty;
            var name = owner is null ? null : Name(owner);
            changes.Add(new AssertionChange(file, assertion.Text, next)
            {
                Test = name,
                Unidentified = name is null ? state : null,
                TestGone = owner is not null && gone.Contains(owner),
            });
        }

        // A test that is gone and held no line of its own to list is still named.
        foreach (var method in gone.Where(m => !lost.Any(a => a.Owner == m)))
        {
            var name = Name(method);
            changes.Add(new AssertionChange(file, name ?? method.Signature, string.Empty) { Test = name, Unidentified = name is null ? state : null, TestGone = true });
        }
    }

    /// <summary>
    /// The assertion helpers that the other C# files of the same test project declare (a base class, a shared support class), read
    /// from the worktree once per project folder. The project is the nearest folder above the file that holds a *.csproj; only
    /// C# files are followed (ADR 0303).
    /// </summary>
    private sealed class ProjectHelpers
    {
        private readonly Dictionary<string, Dictionary<string, HashSet<string>>> _projects = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlySet<string>? For(string worktree, string path)
        {
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var self = Path.GetFullPath(Path.Combine(worktree, path));
            var root = Folder(Path.GetFullPath(worktree), self);
            if (root is null)
            {
                return null;
            }

            if (!_projects.TryGetValue(root, out var files))
            {
                files = Read(root);
                _projects[root] = files;
            }

            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (file, names) in files.Where(f => !string.Equals(f.Key, self, StringComparison.OrdinalIgnoreCase)))
            {
                result.UnionWith(names);
            }

            return result.Count == 0 ? null : result;
        }

        private static string? Folder(string worktree, string file)
        {
            var dir = Path.GetDirectoryName(file);
            while (dir is not null && dir.StartsWith(worktree, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.csproj").Any())
                {
                    return dir;
                }

                dir = Path.GetDirectoryName(dir);
            }

            return null;
        }

        private static Dictionary<string, HashSet<string>> Read(string root)
        {
            var contents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
            {
                var segments = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (segments.Any(s => s is "bin" or "obj"))
                {
                    continue;
                }

                try
                {
                    contents[Path.GetFullPath(file)] = File.ReadAllText(file);
                }
                catch (IOException)
                {
                    // A file that cannot be read declares no helper we can see.
                }
            }

            var first = contents.ToDictionary(c => c.Key, c => AssertionStatements.Helpers(c.Value, c.Key, AssertionPattern()), StringComparer.OrdinalIgnoreCase);
            var all = first.Values.SelectMany(v => v).ToHashSet(StringComparer.Ordinal);
            // A second pass: a helper of one file that asserts through a helper of another.
            return all.Count == 0
                ? first
                : contents.ToDictionary(c => c.Key, c => AssertionStatements.Helpers(c.Value, c.Key, AssertionPattern(), all), StringComparer.OrdinalIgnoreCase);
        }
    }

    // A test whose parameters changed is still that test: the one method of its name on each side that has no exact counterpart.
    private static Dictionary<string, string> SameTests(List<AssertionStatements.Owner> before, List<AssertionStatements.Owner> now)
    {
        var old = before.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var current = now.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var left = before.Where(m => !current.Contains(m.Id)).ToLookup(m => m.Bare, StringComparer.Ordinal);
        return now.Where(m => !old.Contains(m.Id))
            .GroupBy(m => m.Bare, StringComparer.Ordinal)
            .Where(g => g.Count() == 1 && left[g.Key].Count() == 1)
            .ToDictionary(g => g.Single().Id, g => left[g.Key].Single().Id, StringComparer.Ordinal);
    }

    // What a person can do instead of an approval, for a finding no approval covers (ADR 0285).
    private static string CannotBeApproved(string instead, string yourself) =>
        $"This cannot be approved: {instead}, or a person makes a commit on the base branch to {yourself} and the task runs again.";

    // A test method as a block of lines: from its marker line to the line before the next method's marker. The key is the first
    // line that is not an attribute (the method signature, or the it(...) line), so the same method has the same key in two versions.
    private static List<(string Key, string Text)> Blocks(string content)
    {
        var result = new List<(string Key, string Text)>();
        string? key = null;
        var current = new List<string>();
        var open = false;
        var keyIndent = 0;
        void Close()
        {
            if (open)
            {
                // The closing lines of the enclosing class belong to no method.
                while (current.Count > 1 && (current[^1].Trim().Length == 0 || (current[^1].TrimStart().StartsWith('}') && Indent(current[^1]) < keyIndent)))
                {
                    current.RemoveAt(current.Count - 1);
                }

                result.Add((key ?? string.Empty, string.Join("\n", current)));
            }

            current.Clear();
            key = null;
            open = false;
        }

        foreach (var line in Lines(content))
        {
            if (TestMarkerPattern().IsMatch(line) && (!open || key is not null))
            {
                Close();
                open = true;
            }

            if (!open)
            {
                continue;
            }

            current.Add(line);
            var t = line.TrimStart();
            if (key is null && t.Length > 0 && t[0] != '[' && t[0] != '@' && !t.StartsWith("//", StringComparison.Ordinal))
            {
                key = Squash(line);
                keyIndent = Indent(line);
            }
        }

        Close();
        return result;
    }

    // The lines before the first test marker: no test block holds them.
    private static string Preamble(string content) =>
        string.Join("\n", Lines(content).TakeWhile(l => !TestMarkerPattern().IsMatch(l)));

    private static int Indent(string line) => line.Length - line.TrimStart().Length;

    private static string JoinBlocks(string content, HashSet<string> keys) =>
        string.Join("\n", Blocks(content).Where(b => keys.Contains(b.Key)).Select(b => b.Text));

    /// <summary>True when the doubts name the file by its name or its path.</summary>
    internal static bool IsReported(string path, IReadOnlyList<string> doubts)
    {
        var name = Path.GetFileName(path);
        return doubts.Any(d => d.Contains(name, StringComparison.OrdinalIgnoreCase) || d.Replace('\\', '/').Contains(path, StringComparison.OrdinalIgnoreCase));
    }

    private static string[] Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static string Squash(string line) => Regex.Replace(line.Trim(), @"\s+", " ");
}
