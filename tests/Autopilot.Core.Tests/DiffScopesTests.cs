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
}
