using Autopilot.Core.Config;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0170: the project's check runs once after a deploy, marks the task verified or failed, and "Check again" re-runs it.</summary>
public sealed class VerifyCheckRunnerTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private LocalTaskService Tasks()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        return new LocalTaskService(workspace, "shop");
    }

    // The command appends the three variables to "calls.txt", passes when "ok.txt" exists and otherwise fails with output.
    private static VerifyCheckCommand Script() => new()
    {
        Args = OperatingSystem.IsWindows()
            ? ["cmd", "/c", "echo %AUTOPILOT_TASK_ID% %AUTOPILOT_MERGE_COMMIT% %AUTOPILOT_ENVIRONMENT%>> calls.txt & if exist ok.txt (exit 0) else (echo boom ghp_abcdefghijklmnopqrstuvwxyz0123456789 & exit 3)"]
            : ["sh", "-c", "echo $AUTOPILOT_TASK_ID $AUTOPILOT_MERGE_COMMIT $AUTOPILOT_ENVIRONMENT >> calls.txt; if [ -f ok.txt ]; then exit 0; fi; echo boom ghp_abcdefghijklmnopqrstuvwxyz0123456789; exit 3"],
        TimeoutSeconds = 60,
    };

    private VerifyCheckRunner Runner(LocalTaskService tasks, string? env = "dev")
    {
        Directory.CreateDirectory(Path.Combine(_temp, "run"));
        var checks = env is null ? new Dictionary<string, VerifyCheckCommand>() : new Dictionary<string, VerifyCheckCommand> { [env] = Script() };
        return new VerifyCheckRunner(tasks, new VerifyConfig { Environments = ["dev", "prod"], CheckCommand = checks }, Path.Combine(_temp, "run"), _ => "abc123");
    }

    private string[] Calls() => File.ReadAllLines(Path.Combine(_temp, "run", "calls.txt")).Select(l => l.Trim()).ToArray();

    [Fact]
    public async Task A_passing_check_verifies_the_task_once_with_the_task_commit_and_environment_in_its_environment()
    {
        var tasks = Tasks();
        var number = tasks.Add("Ship it", "", ["deployed:dev"]).Number;
        Directory.CreateDirectory(Path.Combine(_temp, "run"));
        File.WriteAllText(Path.Combine(_temp, "run", "ok.txt"), "x");

        var runner = Runner(tasks);
        var outcome = Assert.Single(await runner.RunDueAsync(CancellationToken.None));
        Assert.True(outcome.Passed);
        Assert.Equal([$"{number} abc123 dev"], Calls());
        var labels = tasks.Get(number)!.Labels;
        Assert.Contains("verified:dev", labels);
        Assert.DoesNotContain("verify-failed:dev", labels);
        Assert.Contains(tasks.Show(number)!.History, h => h.Kind == "verify" && h.Summary.Contains("Check dev passed"));

        // A later tick does not run it again.
        Assert.Empty(await runner.RunDueAsync(CancellationToken.None));
        Assert.Single(Calls());
    }

    [Fact]
    public async Task A_failing_check_marks_the_task_failed_with_the_redacted_output_runs_once_and_Check_again_clears_it()
    {
        var tasks = Tasks();
        var number = tasks.Add("Ship it", "", ["deployed:prod"]).Number;
        var runner = Runner(tasks, "prod");

        Assert.False(Assert.Single(await runner.RunDueAsync(CancellationToken.None)).Passed);
        var labels = tasks.Get(number)!.Labels;
        Assert.Contains("verify-failed:prod", labels);
        Assert.DoesNotContain("verified:prod", labels);
        Assert.Single(tasks.List(includeClosed: true));
        var failure = VerifyCheckRunner.FailureText(tasks, number, "prod")!;
        Assert.Contains("boom", failure);
        Assert.DoesNotContain("ghp_abcdefghijklmnopqrstuvwxyz0123456789", failure);

        // Not again on later ticks.
        Assert.Empty(await runner.RunDueAsync(CancellationToken.None));
        Assert.Single(Calls());

        // After a fix, Check again passes: failed is removed, prod and dev are verified.
        File.WriteAllText(Path.Combine(_temp, "run", "ok.txt"), "x");
        Assert.True((await runner.RunAsync(number, "prod", CancellationToken.None)).Passed);
        labels = tasks.Get(number)!.Labels;
        Assert.DoesNotContain("verify-failed:prod", labels);
        Assert.Contains("verified:prod", labels);
        Assert.Contains("verified:dev", labels);
        Assert.Null(VerifyCheckRunner.FailureText(tasks, number, "prod"));
    }

    [Fact]
    public async Task Without_a_check_command_nothing_runs_and_no_label_changes()
    {
        var tasks = Tasks();
        var number = tasks.Add("Ship it", "", ["deployed:dev"]).Number;

        Assert.Empty(await Runner(tasks, null).RunDueAsync(CancellationToken.None));
        Assert.Equal(["deployed:dev"], tasks.Get(number)!.Labels);
        Assert.False(File.Exists(Path.Combine(_temp, "run", "calls.txt")));
        Assert.Null(new VerifyConfig().CheckFor("dev"));
    }

    [Fact]
    public void The_check_command_map_loads_and_an_older_file_without_it_still_loads()
    {
        var config = ConfigLoader.Parse("""{ "verify": { "environments": ["dev"], "checkCommand": { "dev": { "args": ["./check.sh", "dev"], "timeoutSeconds": 90 } } } }""");

        Assert.Equal(["./check.sh", "dev"], config.Verify.CheckFor("DEV")!.Args);
        Assert.Equal(90, config.Verify.CheckFor("dev")!.TimeoutSeconds);
        Assert.Empty(ConfigLoader.Validate(config));
        Assert.Empty(ConfigLoader.Parse("""{ "verify": { "environments": ["dev"] } }""").Verify.CheckCommand);
        Assert.Contains("verify.checkCommand", Assert.Single(ConfigLoader.Validate(ConfigLoader.Parse("""{ "verify": { "checkCommand": { "dev": { "args": [] } } } }"""))));
    }
}
