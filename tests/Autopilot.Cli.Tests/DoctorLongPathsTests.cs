using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>The doctor check for core.longpaths, with a fake git config reader.</summary>
public sealed class DoctorLongPathsTests
{
    /// <summary>A git config reader that returns one fixed value and records each call.</summary>
    private sealed class FakeReader(string? value)
    {
        public List<(string Repo, string Key)> Calls { get; } = [];

        /// <summary>The reads of core.longpaths; doctor also reads other keys (remote, user) for its other checks.</summary>
        public List<(string Repo, string Key)> LongPathsCalls => Calls.Where(c => c.Key == "core.longpaths").ToList();

        public Task<string?> ReadAsync(string repo, string key, CancellationToken ct)
        {
            Calls.Add((repo, key));
            return Task.FromResult(value);
        }
    }

    private static async Task<TestRepo> SetUpRepoAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/App.cs"] = "class App { }\n" });
        Assert.Equal(0, await CliApp.RunAsync(["init", "--project", repo.Root], new CliContext(TextReader.Null, new StringWriter(), new StringWriter())));
        var config = ConfigLoader.Load(repo.Root);
        ConfigLoader.Save(config with { Commands = new CommandsConfig { Build = "echo built", Test = "echo tested" } }, repo.Root);
        return repo;
    }

    private static async Task<(IReadOnlyList<CheckResult> Results, string Out)> DoctorAsync(TestRepo repo, FakeReader reader, bool isWindows)
    {
        var output = new StringWriter();
        var options = new DoctorOptions
        {
            SkipBuild = true,
            CheckTools = false,
            WorktreeRoot = repo.WorktreeRoot,
            AppContainerDetector = () => false,
            GitConfigReader = reader.ReadAsync,
            IsWindows = () => isWindows,
        };
        var results = await DoctorCommand.RunChecksAsync(repo.Root, options, output, CancellationToken.None);
        return (results, output.ToString());
    }

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("yes")]
    [InlineData("1")]
    public async Task Windows_longpaths_true_is_ok(string value)
    {
        using var repo = await SetUpRepoAsync();
        var reader = new FakeReader(value);

        var (results, output) = await DoctorAsync(repo, reader, isWindows: true);

        var check = Assert.Single(results, r => r.Name == DoctorCommand.LongPathsCheckName);
        Assert.Equal(CheckStatus.Ok, check.Status);
        Assert.Contains("OK    git longpaths:", output, StringComparison.Ordinal);
        var call = Assert.Single(reader.LongPathsCalls);
        Assert.Equal("core.longpaths", call.Key);
        Assert.Equal(Path.GetFullPath(repo.Root).TrimEnd('\\', '/'), Path.GetFullPath(call.Repo).TrimEnd('\\', '/'), ignoreCase: true);
    }

    [Fact]
    public async Task Windows_longpaths_false_is_warn_with_fix()
    {
        using var repo = await SetUpRepoAsync();

        var (results, output) = await DoctorAsync(repo, new FakeReader("false"), isWindows: true);

        var check = Assert.Single(results, r => r.Name == DoctorCommand.LongPathsCheckName);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal("git config --local core.longpaths true", check.Fix);
        Assert.Contains("WARN  git longpaths:", output, StringComparison.Ordinal);
        Assert.Contains("Fix: git config --local core.longpaths true", output, StringComparison.Ordinal);
        Assert.DoesNotContain(results, r => r.Status == CheckStatus.Fail);
    }

    [Fact]
    public async Task Windows_longpaths_unset_is_warn_with_fix()
    {
        using var repo = await SetUpRepoAsync();

        var (results, output) = await DoctorAsync(repo, new FakeReader(null), isWindows: true);

        var check = Assert.Single(results, r => r.Name == DoctorCommand.LongPathsCheckName);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal("git config --local core.longpaths true", check.Fix);
        Assert.Contains("not set", check.Detail, StringComparison.Ordinal);
        Assert.Contains("Fix: git config --local core.longpaths true", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Non_windows_skips_and_never_calls_the_reader()
    {
        using var repo = await SetUpRepoAsync();
        var reader = new FakeReader("false");

        var (results, _) = await DoctorAsync(repo, reader, isWindows: false);

        var check = Assert.Single(results, r => r.Name == DoctorCommand.LongPathsCheckName);
        Assert.Equal(CheckStatus.Skip, check.Status);
        Assert.Empty(reader.LongPathsCalls);
    }

    [Fact]
    public async Task Check_without_a_repository_skips_and_never_calls_the_reader()
    {
        var reader = new FakeReader("true");

        var check = await DoctorCommand.LongPathsCheckAsync(null, isWindows: true, reader.ReadAsync, CancellationToken.None);

        Assert.Equal(CheckStatus.Skip, check.Status);
        Assert.Empty(reader.LongPathsCalls);
    }

    [Fact]
    public async Task Doctor_does_not_write_longpaths_config()
    {
        using var repo = await SetUpRepoAsync();
        await repo.GitAsync("config", "--local", "core.longpaths", "false");

        var output = new StringWriter();
        var results = await DoctorCommand.RunChecksAsync(repo.Root, new DoctorOptions
        {
            SkipBuild = true,
            CheckTools = false,
            WorktreeRoot = repo.WorktreeRoot,
            AppContainerDetector = () => false,
            IsWindows = () => true,
        }, output, CancellationToken.None);

        var check = Assert.Single(results, r => r.Name == DoctorCommand.LongPathsCheckName);
        Assert.Equal(CheckStatus.Warn, check.Status);
        var after = await DoctorCommand.ReadGitConfigAsync(repo.Root, "core.longpaths", CancellationToken.None);
        Assert.Equal("false", after);
    }
}
