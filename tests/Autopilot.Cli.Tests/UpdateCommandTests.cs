using System.Net;
using Autopilot.Core.Updates;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot update</c> and <c>autopilot update --check</c> against a fake commits feed and a fake git and dotnet.</summary>
public sealed class UpdateCommandTests : IDisposable
{
    private const string HeadUrl = "https://feed.test/commits/main";
    private const string Head = "9f8e7d6c5b4a39281706f5e4d3c2b1a098765432";

    private readonly TempFolder _temp = new();
    private readonly Feed _feed = new();
    private readonly List<string[]> _runs = [];
    private string _dirty = string.Empty;

    public UpdateCommandTests() => Directory.CreateDirectory(_temp.Combine("clone", ".git"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class Feed : HttpMessageHandler
    {
        public bool Offline { get; set; }

        public bool SameCommit { get; set; }

        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Offline)
            {
                throw new HttpRequestException("offline");
            }

            var json = request.RequestUri!.ToString() == HeadUrl
                ? "{\"sha\":\"" + (SameCommit ? "abc1234def5678" : Head) + "\",\"commit\":{\"message\":\"fix: third\"}}"
                : "{\"status\":\"ahead\",\"ahead_by\":2,\"commits\":[{\"sha\":\"1111111aaaa\",\"commit\":{\"message\":\"feat: first\"}},{\"sha\":\"" + Head + "\",\"commit\":{\"message\":\"fix: third\"}}]}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class Runner(UpdateCommandTests owner) : IUpdateRunner
    {
        public Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
        {
            string[] call = [file, .. arguments];
            owner._runs.Add(call);
            return Task.FromResult(call switch
            {
                ["git", "status", ..] => new RunOutcome(0, owner._dirty),
                ["git", "rev-parse", ..] => new RunOutcome(0, "main\n"),
                ["git", "rev-list", ..] => new RunOutcome(0, "55\n"),
                _ => new RunOutcome(0, "ok"),
            });
        }
    }

    private async Task<(int Exit, string Out)> RunAsync(bool globalTool, params string[] args)
    {
        var tools = _temp.Combine("tools");
        var output = new StringWriter();
        var context = new CliContext(TextReader.Null, output, new StringWriter())
        {
            DoctorChecksTools = false,
            Updates = new UpdateOptions
            {
                Current = new AppVersion("0.9.0", "abc1234"),
                Feed = new CommitFeedOptions { HeadUrl = HeadUrl, CompareUrl = "https://feed.test/compare/{base}...{head}", CompareWebUrl = "https://feed.test/web/{base}...{head}" },
                Http = new HttpClient(_feed),
                Runner = new Runner(this),
                ToolsFolder = tools,
                ProcessPath = globalTool ? Path.Combine(tools, "autopilot") : _temp.Combine("elsewhere", "autopilot"),
                BuiltFrom = _temp.Combine("clone"),
                RunsInPlace = true,
            },
        };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString());
    }

    [Fact]
    public async Task Check_reports_the_commits_behind_main_and_installs_nothing()
    {
        var (exit, output) = await RunAsync(true, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("Autopilot 0.9.0 (abc1234)", output, StringComparison.Ordinal);
        Assert.Contains("2 commits behind main (9f8e7d6)", output, StringComparison.Ordinal);
        Assert.Contains("  9f8e7d6 fix: third", output, StringComparison.Ordinal);
        Assert.True(output.IndexOf("fix: third", StringComparison.Ordinal) < output.IndexOf("feat: first", StringComparison.Ordinal));
        Assert.Empty(_runs);
        Assert.False(Directory.Exists(_temp.Combine("ws", "updates", "0.9.0-main.55")));
    }

    [Fact]
    public async Task Check_says_so_when_the_commit_is_the_head_of_main()
    {
        _feed.SameCommit = true;

        var (exit, output) = await RunAsync(true, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("This is the latest commit of main.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_offline_is_a_quiet_note_and_exit_zero()
    {
        _feed.Offline = true;

        var (exit, output) = await RunAsync(true, "update", "--check");

        Assert.Equal(0, exit);
        Assert.Contains("Could not reach GitHub", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_pulls_packs_and_runs_dotnet_tool_update()
    {
        var (exit, output) = await RunAsync(true, "update");

        Assert.Equal(0, exit);
        Assert.Contains("Autopilot 0.9.0-main.55 is installed", output, StringComparison.Ordinal);
        var folder = _temp.Combine("ws", "updates", "0.9.0-main.55");
        Assert.Contains(_runs, r => r is ["git", "pull", "--ff-only", "origin", "main"]);
        Assert.Contains(_runs, r => r.SequenceEqual(["dotnet", "tool", "update", "--global", "Autopilot", "--version", "0.9.0-main.55", "--add-source", folder]));
    }

    [Fact]
    public async Task Update_of_a_clone_with_local_changes_is_refused()
    {
        _dirty = " M src/File.cs\n";

        var (exit, output) = await RunAsync(true, "update");

        Assert.Equal(1, exit);
        Assert.Contains("local changes", output, StringComparison.Ordinal);
        Assert.Contains("git pull --ff-only origin main", output, StringComparison.Ordinal);
        Assert.DoesNotContain(_runs, r => r[1] == "pull");
    }

    [Fact]
    public async Task Update_of_a_copy_that_is_not_a_global_tool_prints_the_commands()
    {
        var (exit, output) = await RunAsync(false, "update");

        Assert.Equal(1, exit);
        Assert.Contains("dotnet pack src/Autopilot.Cli -c Release -o artifacts", output, StringComparison.Ordinal);
        Assert.Empty(_runs);
    }

    [Fact]
    public async Task The_clone_option_is_remembered_in_the_workspace()
    {
        var other = _temp.Combine("other");
        Directory.CreateDirectory(Path.Combine(other, ".git"));

        await RunAsync(true, "update", "--check", "--clone", other);
        var (exit, _) = await RunAsync(true, "update");

        Assert.Equal(0, exit);
        Assert.Contains(_runs, r => r[0] == "git" && r[1] == "pull");
    }
}
