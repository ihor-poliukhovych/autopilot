using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Gate;

public sealed class GateHistoryTests : IDisposable
{
    private static readonly IReadOnlyList<string> TestPaths = new GateConfig().TestPaths;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-gatehistory-" + Guid.NewGuid().ToString("N")[..8]);

    public GateHistoryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    private static List<ChangeSize> Sizes(params (int Files, int Lines)[] sizes) => [.. sizes.Select(s => new ChangeSize(s.Files, s.Lines))];

    [Fact]
    public void A_warning_hint_is_given_when_the_90th_percentile_of_files_is_above_the_limit()
    {
        // 10 changes: 9 in 10 touch up to 9 files, the limit is 6.
        var changes = Sizes((2, 20), (3, 30), (4, 40), (5, 50), (6, 60), (7, 70), (8, 80), (9, 90), (9, 100), (20, 120));

        var hints = GateHistory.Hints(changes, new GateConfig());

        var hint = Assert.Single(hints);
        Assert.Equal("gate.maxFilesChanged", hint.Field);
        Assert.Equal(9, hint.Percentile90);
        Assert.Equal(6, hint.Limit);
        Assert.Equal(9, hint.Suggested);
        Assert.Equal(10, hint.Changes);
    }

    [Fact]
    public void A_hint_is_given_for_source_lines_above_the_limit_with_a_rounded_suggestion()
    {
        var changes = Sizes((1, 100), (1, 120), (1, 140), (1, 160), (1, 233), (1, 300));

        var hint = Assert.Single(GateHistory.Hints(changes, new GateConfig()));

        Assert.Equal("gate.maxSourceLinesChanged", hint.Field);
        Assert.Equal(300, hint.Percentile90);
        Assert.Equal(150, hint.Limit);
        Assert.Equal(300, hint.Suggested);
    }

    [Fact]
    public void No_hint_when_the_history_is_within_the_limits()
    {
        var changes = Sizes((1, 10), (2, 20), (3, 30), (4, 40), (5, 50), (6, 150), (6, 100), (2, 5), (1, 1), (40, 900));

        Assert.Empty(GateHistory.Hints(changes, new GateConfig()));
    }

    [Fact]
    public void No_hint_when_the_history_is_too_short_to_judge()
    {
        var changes = Sizes((50, 900), (50, 900), (50, 900), (50, 900));

        Assert.True(changes.Count < GateHistory.MinimumChanges);
        Assert.Empty(GateHistory.Hints(changes, new GateConfig()));
    }

    [Fact]
    public void Percentile90_uses_the_nearest_rank()
    {
        Assert.Equal(0, GateHistory.Percentile90([]));
        Assert.Equal(7, GateHistory.Percentile90([7]));
        Assert.Equal(9, GateHistory.Percentile90([1, 2, 3, 4, 5, 6, 7, 8, 9, 10]));
        Assert.Equal(10, GateHistory.Percentile90([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11]));
    }

    [Fact]
    public void Parse_leaves_test_files_out_like_the_gate_and_skips_empty_commits()
    {
        var log = "\u0001aaa\n\n3\t1\tsrc/a.cs\n5\t0\ttests/aTests.cs\n-\t-\tsrc/logo.png\n\u0001bbb\n\u0001ccc\n\n2\t2\tsrc/b.cs\n";

        var sizes = GateHistory.Parse(log, TestPaths);

        Assert.Equal([new ChangeSize(2, 4), new ChangeSize(1, 4)], sizes);
    }

    [Fact]
    public async Task ReadAsync_counts_a_merge_as_the_whole_change_on_the_first_parent()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "config", "--local", "user.name", "t");
        await GitAsync(repo, "config", "--local", "user.email", "t@example.com");
        await GitAsync(repo, "config", "--local", "commit.gpgsign", "false");
        Write(repo, "src/a.cs", "a\n");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", "init");

        await GitAsync(repo, "checkout", "-q", "-b", "feature");
        Write(repo, "src/b.cs", "b\nb\n");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", "b");
        Write(repo, "src/c.cs", "c\n");
        Write(repo, "tests/cTests.cs", "t\n");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", "c");
        await GitAsync(repo, "checkout", "-q", "main");
        await GitAsync(repo, "merge", "-q", "--no-ff", "-m", "merge feature", "feature");

        var sizes = await GateHistory.ReadAsync(repo, "main", TestPaths);

        // Newest first: the merge (b.cs and c.cs, the test file not counted), then the first commit.
        Assert.Equal([new ChangeSize(2, 3), new ChangeSize(1, 1)], sizes);
    }

    [Fact]
    public async Task ReadAsync_returns_nothing_for_a_folder_that_is_not_a_repository()
    {
        Assert.Empty(await GateHistory.ReadAsync(_root, "main", TestPaths));
    }

    private static void Write(string repo, string path, string text)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StandardError}");
    }
}
