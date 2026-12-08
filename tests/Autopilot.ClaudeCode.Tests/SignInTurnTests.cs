using Autopilot.Core;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>The runner gives each run the config folder of the next sign-in in turn (ADR 0074).</summary>
public sealed class SignInTurnTests : IDisposable
{
    private readonly string _dir = TestData.NewTempDirectory();

    private string Seen => Path.Combine(_dir, "seen.txt");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private ClaudeCodeRunner Runner(params string[] signIns)
    {
        var ws = new Autopilot.Core.Workspace.Workspace(Path.Combine(_dir, "ws"));
        var list = new ClaudeSignIns(new WorkspaceSettings(ws));
        foreach (var name in signIns)
        {
            list.Add(name, Path.Combine(_dir, name));
        }

        bool windows = OperatingSystem.IsWindows();
        string script = Path.Combine(_dir, windows ? "fake.cmd" : "fake.sh");
        File.WriteAllText(script, windows
            ? $"@echo [%CLAUDE_CONFIG_DIR%]>>\"{Seen}\"\r\n"
            : $"echo \"[$CLAUDE_CONFIG_DIR]\" >> \"{Seen}\"\n");
        return new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            SignIns = new ClaudeSignInRotation(ws),
            ConfigureProcess = info =>
            {
                info.FileName = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
                info.ArgumentList.Clear();
                if (windows)
                {
                    info.ArgumentList.Add("/c");
                }

                info.ArgumentList.Add(script);
            },
        });
    }

    private Task<AgentRunResult> RunAsync(ClaudeCodeRunner runner, string? signIn = null)
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var request = TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")) with { SignIn = signIn };
        return runner.RunAsync(request, CancellationToken.None);
    }

    private string[] Folders() => File.ReadAllLines(Seen).Select(l => l.Trim().Trim('[', ']')).ToArray();

    [Fact]
    public async Task Consecutive_runs_alternate_between_two_sign_ins_and_name_them()
    {
        var runner = Runner("one", "two");

        var names = new List<string?>();
        for (var i = 0; i < 3; i++)
        {
            names.Add((await RunAsync(runner)).SignIn);
        }

        Assert.Equal(["one", "two", "one"], names);
        Assert.Equal([Path.Combine(_dir, "one"), Path.Combine(_dir, "two"), Path.Combine(_dir, "one")], Folders());
    }

    [Fact]
    public async Task A_run_that_names_its_sign_in_uses_it_and_does_not_move_the_turn()
    {
        var runner = Runner("one", "two");

        var resumed = await RunAsync(runner, "two");
        var next = await RunAsync(runner);

        Assert.Equal("two", resumed.SignIn);
        Assert.Equal("one", next.SignIn);
        Assert.Equal([Path.Combine(_dir, "two"), Path.Combine(_dir, "one")], Folders());
    }

    [Fact]
    public async Task A_sign_in_that_was_removed_fails_the_run_without_starting_it()
    {
        var runner = Runner("one", "two");

        var result = await RunAsync(runner, "gone");

        Assert.False(result.Succeeded);
        Assert.Contains("\"gone\"", result.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Seen));
    }

    [Fact]
    public async Task With_no_sign_in_added_the_run_is_the_default_one_and_the_folder_is_left_as_it_is()
    {
        var runner = Runner();

        var result = await RunAsync(runner);

        Assert.Equal("default", result.SignIn);
        Assert.DoesNotContain(Path.Combine(_dir, "one"), File.ReadAllText(Seen), StringComparison.Ordinal);
    }
}
