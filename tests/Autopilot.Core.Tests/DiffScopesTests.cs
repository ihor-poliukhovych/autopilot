using Autopilot.Core.Diff;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests;

public sealed class DiffScopesTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "diff-scopes-" + Guid.NewGuid().ToString("N"));
    private readonly string _runs = Path.Combine(Path.GetTempPath(), "diff-scopes-run-" + Guid.NewGuid().ToString("N"));
    private readonly GitClient _git;

    public DiffScopesTests()
    {
        Directory.CreateDirectory(_repo);
        Directory.CreateDirectory(_runs);
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "t@example.com");
        Git("config", "user.name", "t");
        _git = new GitClient(_repo);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _repo, _runs })
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) { File.SetAttributes(f, FileAttributes.Normal); }
            Directory.Delete(dir, true);
        }
    }

    private string Git(params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = _repo, RedirectStandardOutput = true };
        foreach (var a in args) { psi.ArgumentList.Add(a); }
        using var p = Autopilot.Core.Process.GitExecutable.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o.Trim();
    }

    private async Task<string> CommitAsync(string file, string content, string kind)
    {
        File.WriteAllText(Path.Combine(_repo, file), content);
        var commit = await _git.CommitAllAsync(_repo, $"{kind}: {file}");
        await DiffScopes.RecordAsync(_runs, kind, commit);
        return commit!;
    }

    [Fact]
    public async Task Each_scope_shows_only_the_commits_of_its_step_and_the_whole_branch_shows_all()
    {
        await CommitAsync("base.txt", "base", "unrecorded");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("RedTests.cs", "red", DiffScopes.RedTest);
        await CommitAsync("Fix.cs", "fix one", DiffScopes.Implement);
        await CommitAsync("Fix2.cs", "fix two", DiffScopes.Implement);
        await CommitAsync("Review.cs", "review fix", DiffScopes.SelfReview);

        var whole = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 100_000);
        Assert.Equal(DiffScopes.Whole, whole.Scope);
        Assert.Equal(["whole", "redtest", "implement", "selfreview"], whole.Scopes.Select(s => s.Id));
        Assert.All(new[] { "RedTests.cs", "Fix.cs", "Fix2.cs", "Review.cs" }, f => Assert.Contains($"b/{f}", whole.Diff));

        var red = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "redtest", 100_000);
        Assert.Equal("redtest", red.Scope);
        Assert.Contains("b/RedTests.cs", red.Diff);
        Assert.DoesNotContain("b/Fix.cs", red.Diff);

        var implement = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "implement", 100_000);
        Assert.Contains("b/Fix.cs", implement.Diff);
        Assert.Contains("b/Fix2.cs", implement.Diff);
        Assert.DoesNotContain("b/RedTests.cs", implement.Diff);
        Assert.DoesNotContain("b/Review.cs", implement.Diff);

        var review = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "selfreview", 100_000);
        Assert.Contains("b/Review.cs", review.Diff);
        Assert.DoesNotContain("b/Fix.cs", review.Diff);
    }

    [Fact]
    public async Task Every_scope_returns_its_files_parsed_into_numbered_lines()
    {
        await CommitAsync("base.txt", "one\ntwo\n", "unrecorded");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("base.txt", "one\nTWO\n", DiffScopes.Implement);
        await CommitAsync("New.cs", "a\n", DiffScopes.SelfReview);

        var whole = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 100_000);
        Assert.Equal(["New.cs", "base.txt"], whole.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        var changed = whole.Files.Single(f => f.Path == "base.txt");
        Assert.Equal((1, 1), (changed.Added, changed.Removed));
        var lines = changed.Hunks.SelectMany(h => h.Lines).ToList();
        Assert.Contains(lines, l => l is { Kind: "del", OldNumber: 2, NewNumber: null, Text: "two" });
        Assert.Contains(lines, l => l is { Kind: "add", OldNumber: null, NewNumber: 2, Text: "TWO" });

        var review = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "selfreview", 100_000);
        Assert.Equal(["New.cs"], review.Files.Select(f => f.Path));
    }

    [Fact]
    public async Task A_scope_with_no_commits_is_not_offered_and_an_unknown_scope_falls_back_to_the_whole_branch()
    {
        await CommitAsync("base.txt", "base", "unrecorded");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("Fix.cs", "fix", DiffScopes.Implement);

        var unknown = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "selfreview", 100_000);
        Assert.Equal(["whole", "implement"], unknown.Scopes.Select(s => s.Id));
        Assert.Equal(DiffScopes.Whole, unknown.Scope);
        Assert.Contains("b/Fix.cs", unknown.Diff);

        var bogus = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "../etc", 100_000);
        Assert.Equal(DiffScopes.Whole, bogus.Scope);
    }

    [Fact]
    public async Task A_recorded_commit_that_is_not_on_the_branch_is_ignored_and_a_long_diff_is_cut()
    {
        await CommitAsync("base.txt", "base", "unrecorded");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "other");
        await CommitAsync("Gone.cs", "gone", DiffScopes.RedTest);
        Git("checkout", "-q", "main");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("Fix.cs", new string('x', 500), DiffScopes.Implement);

        var cut = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 50);
        Assert.Equal(["whole", "implement"], cut.Scopes.Select(s => s.Id));
        Assert.True(cut.Truncated);
        Assert.Equal(50, cut.Diff.Length);
    }

    [Fact]
    public async Task A_missing_branch_gives_an_empty_whole_branch_diff_and_a_nothing_to_commit_is_not_recorded()
    {
        await DiffScopes.RecordAsync(_runs, DiffScopes.Implement, null);
        Assert.Empty(DiffScopes.Load(_runs));
        await CommitAsync("base.txt", "base", "unrecorded");
        var result = await DiffScopes.ReadAsync(_git, _runs, Git("rev-parse", "HEAD"), "no-such-branch", null, 1000);
        Assert.Equal(string.Empty, result.Diff);
        Assert.Equal(["whole"], result.Scopes.Select(s => s.Id));
    }

    [Fact]
    public async Task A_cut_diff_keeps_only_complete_files_and_counts_the_ones_left_out()
    {
        await CommitAsync("base.txt", "base", "unrecorded");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        foreach (var name in new[] { "A.cs", "B.cs", "C.cs" }) { await CommitAsync(name, "one\ntwo\n", DiffScopes.Implement); }

        var full = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 100_000);
        Assert.Equal((false, 0, 3), (full.Truncated, full.OmittedFiles, full.Files.Count));
        var secondStart = full.Diff.IndexOf("diff --git a/B.cs", StringComparison.Ordinal);
        var thirdStart = full.Diff.IndexOf("diff --git a/C.cs", StringComparison.Ordinal);

        async Task<(int Shown, int Omitted)> CutAsync(int max)
        {
            var cut = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, max);
            Assert.True(cut.Truncated);
            Assert.All(cut.Files, f => Assert.Equal(2, f.Added));
            return (cut.Files.Count, cut.OmittedFiles);
        }

        Assert.Equal((2, 1), await CutAsync(full.Diff.Length - 1));
        Assert.Equal((2, 1), await CutAsync(thirdStart));
        Assert.Equal((1, 2), await CutAsync(thirdStart - 1));
        Assert.Equal((1, 2), await CutAsync(secondStart));
        Assert.Equal((0, 3), await CutAsync(secondStart - 1));
    }

    [Fact]
    public async Task A_file_changed_by_two_commits_of_one_step_has_one_entry_for_each()
    {
        await CommitAsync("base.txt", "base", "unrecorded");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("Fix.cs", "one\n", DiffScopes.Implement);
        await CommitAsync("Fix.cs", "one\ntwo\n", DiffScopes.Implement);

        var step = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "implement", 100_000);
        Assert.Equal([("Fix.cs", true), ("Fix.cs", false)], step.Files.Select(f => (f.Path, f.IsNew)));
    }

    [Fact]
    public async Task Files_without_lines_get_their_marks_from_the_header_of_git()
    {
        File.WriteAllBytes(Path.Combine(_repo, "old.bin"), [0, 1, 2]);
        File.WriteAllText(Path.Combine(_repo, "gone-empty.txt"), string.Empty);
        File.WriteAllText(Path.Combine(_repo, "filled.txt"), string.Empty);
        File.WriteAllText(Path.Combine(_repo, "run.sh"), "echo\n");
        await CommitAsync("from.txt", "a name that moves\n", "unrecorded");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        // The index carries the mode, so the test does not depend on a file system with an executable bit.
        Git("config", "core.fileMode", "false");
        Git("update-index", "--chmod=+x", "run.sh");
        Git("mv", "from.txt", "to.txt");
        File.Delete(Path.Combine(_repo, "old.bin"));
        File.WriteAllBytes(Path.Combine(_repo, "new.bin"), [0, 7, 7, 7, 9, 9, 9]);
        File.WriteAllText(Path.Combine(_repo, "filled.txt"), "first\n");
        await CommitAsync("new-empty.txt", string.Empty, DiffScopes.Implement);

        var files = (await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 100_000)).Files.ToDictionary(f => f.Path);
        (bool, bool, bool) Marks(string path) => (files[path].IsNew, files[path].IsDeleted, files[path].IsBinary);
        Assert.Equal((true, false, true), Marks("new.bin"));
        Assert.Equal((false, true, true), Marks("old.bin"));
        Assert.Equal((true, false, false), Marks("new-empty.txt"));
        // An empty file that gets its first line is changed, not new, although its hunk starts at -0,0.
        Assert.StartsWith("@@ -0,0 ", Assert.Single(files["filled.txt"].Hunks).Header, StringComparison.Ordinal);
        Assert.Equal((false, false, false), Marks("filled.txt"));
        Assert.Equal(("100644", "100755"), (files["run.sh"].OldMode, files["run.sh"].NewMode));
        Assert.Equal(("from.txt", null), (files["to.txt"].OldPath, files["to.txt"].OldMode));
        Assert.All(new[] { "new.bin", "old.bin", "new-empty.txt", "run.sh", "to.txt" }, p => Assert.Empty(files[p].Hunks));

        // In a commit of its own: git reads a deleted and a new empty file in one diff as a rename.
        File.Delete(Path.Combine(_repo, "gone-empty.txt"));
        await CommitAsync("note.txt", "note\n", DiffScopes.SelfReview);
        var gone = (await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", "selfreview", 100_000)).Files.Single(f => f.Path == "gone-empty.txt");
        Assert.Equal((false, true, false, 0), (gone.IsNew, gone.IsDeleted, gone.IsBinary, gone.Hunks.Count));
    }

    private static string Lines(int count, string text = "x") => string.Concat(Enumerable.Repeat(text + "\n", count));

    [Fact]
    public async Task A_change_of_exactly_5000_lines_has_its_lines_and_one_line_more_lists_the_files_only()
    {
        await CommitAsync("base.txt", "base\n", "base");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("a.txt", Lines(DiffScopes.MaxChangedLines), DiffScopes.Implement);

        var limit = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 10_000_000);
        Assert.False(limit.Large);
        Assert.Equal(DiffScopes.MaxChangedLines, limit.Files.Single().Hunks.Sum(h => h.Lines.Count));

        var head = await CommitAsync("b.txt", "one\n", DiffScopes.Implement);
        var over = await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 10_000_000);
        Assert.True(over.Large);
        Assert.Equal(head, over.Head);
        Assert.Equal(string.Empty, over.Diff);
        Assert.Equal(2, over.Files.Count);
        Assert.All(over.Files, f => Assert.Empty(f.Hunks));
    }

    [Fact]
    public async Task A_file_over_2000_changed_lines_or_over_the_byte_limit_is_too_big_and_has_no_lines()
    {
        await CommitAsync("base.txt", "base\n", "base");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("fits.txt", Lines(DiffScopes.MaxFileLines), DiffScopes.Implement);
        await CommitAsync("lines.txt", Lines(DiffScopes.MaxFileLines + 1), DiffScopes.Implement);
        await CommitAsync("long.txt", new string('x', (int)DiffScopes.MaxFileBytes) + "\n", DiffScopes.Implement);
        await CommitAsync("longer.txt", new string('x', (int)DiffScopes.MaxFileBytes + 1) + "\n", DiffScopes.Implement);
        // Two bytes a letter: the limit counts bytes, as the size of a file does.
        await CommitAsync("letters.txt", new string('\u00e9', ((int)DiffScopes.MaxFileBytes / 2) + 1) + "\n", DiffScopes.Implement);
        await CommitAsync("more.txt", Lines(1000), DiffScopes.Implement);

        var listed = (await DiffScopes.ReadAsync(_git, _runs, baseCommit, "task", null, 1000)).Files;
        foreach (var (path, tooBig) in new[] { ("fits.txt", false), ("lines.txt", true), ("long.txt", false), ("longer.txt", true), ("letters.txt", true) })
        {
            var file = await DiffScopes.ReadFileAsync(_git, _runs, baseCommit, "task", null, path, 0);
            Assert.Equal((path, tooBig), (path, file!.TooBig));
            Assert.Equal(tooBig, file.Hunks.Count == 0);
            Assert.Equal(tooBig, listed.Single(f => f.Path == path).TooBig);
        }
    }

    [Fact]
    public async Task Unchanged_lines_of_a_binary_file_or_one_over_1_MB_are_not_given_and_the_answer_says_why()
    {
        await CommitAsync("big.txt", Lines(600_000), "base");
        await CommitAsync("data.bin", "a\0b\n", "base");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("big.txt", Lines(600_000) + "end\n", DiffScopes.Implement);
        await CommitAsync("data.bin", "a\0c\n", DiffScopes.Implement);

        var big = await DiffScopes.ReadContextAsync(_git, baseCommit, "task", "big.txt", 1, 10);
        Assert.Equal(("toobig", 0), (big!.Kind, big.Lines.Count));
        var binary = await DiffScopes.ReadContextAsync(_git, baseCommit, "task", "data.bin", 1, 10);
        Assert.Equal(("binary", 0), (binary!.Kind, binary.Lines.Count));
    }

    [Fact]
    public async Task One_file_of_a_step_scope_has_only_what_that_commit_of_the_step_changed()
    {
        await CommitAsync("base.txt", "base\n", "base");
        var baseCommit = Git("rev-parse", "HEAD");
        Git("checkout", "-q", "-b", "task");
        await CommitAsync("Fix.cs", "one\n", DiffScopes.Implement);
        await CommitAsync("Fix.cs", "one\ntwo\n", DiffScopes.Implement);
        await CommitAsync("Fix.cs", "one\ntwo\nthree\n", DiffScopes.SelfReview);

        async Task<string[]> AddedAsync(string scope, int occurrence) =>
            (await DiffScopes.ReadFileAsync(_git, _runs, baseCommit, "task", scope, "Fix.cs", occurrence))?.Hunks.SelectMany(h => h.Lines).Where(l => l.Kind == "add").Select(l => l.Text).ToArray() ?? ["no such file"];

        Assert.Equal(["one"], await AddedAsync(DiffScopes.Implement, 0));
        Assert.Equal(["two"], await AddedAsync(DiffScopes.Implement, 1));
        Assert.Equal(["no such file"], await AddedAsync(DiffScopes.Implement, 2));
        Assert.Equal(["three"], await AddedAsync(DiffScopes.SelfReview, 0));
        Assert.Equal(["one", "two", "three"], await AddedAsync(DiffScopes.Whole, 0));
    }
}
