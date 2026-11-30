using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>Doctor says what it is doing during the slow build and test step, and ends with a count summary.</summary>
public sealed class DoctorProgressTests
{
    private const string Passed = "echo Passed!  - Failed: 0, Passed: 1, Skipped: 0, Total: 1";

    private static string Slow => OperatingSystem.IsWindows() ? "ping -n 4 127.0.0.1 > nul" : "sleep 3";

    private static async Task<TestRepo> RepoAsync(string build, string test)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["src/App.cs"] = "class App { }\n" });
        ConfigLoader.Save(new AutopilotConfig { WritablePaths = ["src/**"], Commands = new CommandsConfig { Build = build, Test = test } }, repo.Root);
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot", "tasks"));
        return repo;
    }

    private static async Task<(IReadOnlyList<CheckResult> Results, string Text)> RunAsync(TestRepo repo, bool skipBuild = false, bool inPlace = false)
    {
        var output = new StringWriter();
        var results = await DoctorCommand.RunChecksAsync(repo.Root,
            new DoctorOptions { SkipBuild = skipBuild, InPlace = inPlace, CheckTools = false, WorktreeRoot = repo.WorktreeRoot, ProgressInterval = TimeSpan.FromMilliseconds(300) },
            output, CancellationToken.None);
        return (results, output.ToString());
    }

    [Fact]
    public async Task Clean_checkout_prints_a_running_line_before_the_build_result_and_elapsed_updates()
    {
        using var repo = await RepoAsync(Slow, Passed);

        var (_, text) = await RunAsync(repo);

        var running = text.IndexOf("running build and tests on a clean checkout (can take minutes; use --skip-build to skip)", StringComparison.Ordinal);
        var result = text.IndexOf("build command", StringComparison.Ordinal);
        Assert.True(running >= 0, text);
        Assert.True(result > running, text);
        Assert.Contains("still running build and tests (", text, StringComparison.Ordinal);
        Assert.Contains("s elapsed)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task In_place_prints_separate_build_and_test_lines()
    {
        using var repo = await RepoAsync("echo built", Passed);

        var (_, text) = await RunAsync(repo, inPlace: true);

        var build = text.IndexOf("running build", StringComparison.Ordinal);
        var tests = text.IndexOf("running tests", StringComparison.Ordinal);
        var buildResult = text.IndexOf("build command", StringComparison.Ordinal);
        Assert.True(build >= 0 && tests > build, text);
        Assert.True(buildResult > tests || buildResult > build, text);
    }

    [Fact]
    public async Task Skip_build_prints_no_running_line_and_keeps_the_skips()
    {
        using var repo = await RepoAsync(Slow, Passed);

        var (results, text) = await RunAsync(repo, skipBuild: true);

        Assert.DoesNotContain("running build", text, StringComparison.Ordinal);
        Assert.DoesNotContain("running tests", text, StringComparison.Ordinal);
        Assert.DoesNotContain("still running", text, StringComparison.Ordinal);
        Assert.Equal(CheckStatus.Skip, results.Single(r => r.Name == "build command").Status);
        Assert.Equal(CheckStatus.Skip, results.Single(r => r.Name == "test command").Status);
    }

    [Fact]
    public async Task Summary_counts_match_the_printed_lines_and_the_exit_code_is_unchanged()
    {
        using var repo = await RepoAsync("echo built", Passed);
        var context = new CliContext(TextReader.Null, new StringWriter(), new StringWriter()) { WorktreeRoot = repo.WorktreeRoot, DoctorChecksTools = false };

        var exit = await CliApp.RunAsync(["doctor", "--skip-build", "--project", repo.Root], context);

        var text = context.Out.ToString()!;
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        int Count(string status) => lines.Count(l => l.StartsWith(status + " ", StringComparison.Ordinal) || l.StartsWith("  " + status + " ", StringComparison.Ordinal));
        var summary = lines.Single(l => l.StartsWith("Summary:", StringComparison.Ordinal));
        var expected = $"Summary: {Count("OK")} OK, {Count("WARN")} WARN, {Count("FAIL")} FAIL, {Count("SKIP")} SKIP";
        Assert.Equal(expected, summary);
        Assert.Equal(Count("FAIL") == 0 ? 0 : 1, exit);
    }

    [Fact]
    public void Summary_counts_each_status()
    {
        var summary = DoctorCommand.Summary([
            new(CheckStatus.Ok, "a", ""), new(CheckStatus.Ok, "b", ""), new(CheckStatus.Warn, "c", ""), new(CheckStatus.Skip, "d", ""), new(CheckStatus.Fail, "e", "")]);

        Assert.Equal("Summary: 2 OK, 1 WARN, 1 FAIL, 1 SKIP", summary);
    }
}
