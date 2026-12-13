using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Process;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0169: the deployed check labels merged tasks whose merge commit is in the commit an environment reports.</summary>
public sealed class DeployedCheckTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", "deployed-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    private static async Task<string> GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    /// <summary>Three commits (old, merge, newer); the task is merged at the second.</summary>
    private async Task<(DeployedCheck Check, LocalTaskService Tasks, int Number, string Old, string Newer, Func<ProcessResult> Answer, DeployedReadStore Store)> SetupAsync(VerifyConfig verify, string[]? labels = null)
    {
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        var shas = new List<string>();
        foreach (var n in new[] { "1", "2", "3" })
        {
            File.WriteAllText(Path.Combine(repo, "f.txt"), n);
            await GitAsync(repo, "add", "--all");
            await GitAsync(repo, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", n);
            shas.Add(await GitAsync(repo, "rev-parse", "HEAD"));
        }

        var workspace = new Ws(Path.Combine(_temp, "ws"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        var tasks = new LocalTaskService(workspace, "shop");
        var task = tasks.Import(new TaskImport("github:acme/widgets#1", "Broken", "text", labels ?? [], false)).Task;
        tasks.Events.Record(TaskEventNames.Released, task.Number, shas[1], e => e with { Commit = shas[1] });
        var store = new DeployedReadStore(Path.Combine(_temp, "deployed.json"));
        Func<ProcessResult> answer = () => new ProcessResult(0, shas[2] + "\n", string.Empty, shas[2], false, TimeSpan.Zero);
        var check = new DeployedCheck(tasks, new GitClient(repo), verify, store, (_, _) => Task.FromResult(answer()));
        return (check, tasks, task.Number, shas[0], shas[2], () => answer(), store);
    }

    private static VerifyConfig Verify(params string[] environments) => new()
    {
        Environments = environments,
        DeployedCommitCommand = environments.ToDictionary(e => e, _ => (IReadOnlyList<string>)["print-commit"]),
    };

    [Fact]
    public async Task A_deployed_task_gets_the_label_and_a_history_line_once_and_no_verified_label()
    {
        var (check, tasks, number, _, newer, _, store) = await SetupAsync(Verify("dev"));

        var lines = await check.RunAsync();
        await check.RunAsync();

        var shown = tasks.Show(number)!;
        Assert.Equal(["deployed:dev"], shown.Task.Labels);
        Assert.Single(shown.History, h => h.Summary.StartsWith("Deployed on dev as " + newer[..7], StringComparison.Ordinal));
        Assert.Single(lines);
        Assert.Equal(newer, Assert.Single(store.List()).Commit);
    }

    [Fact]
    public async Task An_older_commit_a_failed_command_or_text_that_is_no_commit_change_no_task_and_log_one_line()
    {
        var (check, tasks, number, old, _, _, _) = await SetupAsync(Verify("dev"));
        var before = tasks.Show(number)!.History.Count;

        var repo = Path.Combine(_temp, "repo");
        foreach (var result in new[]
        {
            new ProcessResult(0, old, string.Empty, old, false, TimeSpan.Zero),
            new ProcessResult(3, string.Empty, "boom", "boom", false, TimeSpan.Zero),
            new ProcessResult(0, "not a commit", string.Empty, "not a commit", false, TimeSpan.Zero),
            new ProcessResult(0, string.Empty, string.Empty, string.Empty, true, TimeSpan.Zero),
        })
        {
            var run = new DeployedCheck(tasks, new GitClient(repo), Verify("dev"), new DeployedReadStore(Path.Combine(_temp, "x.json")), (_, _) => Task.FromResult(result));
            var lines = await run.RunAsync();
            // An older commit is a good answer (no line); the three bad answers write one line each.
            Assert.Equal(result.StandardOutput == old ? 0 : 1, lines.Count);
        }

        Assert.Empty(tasks.Show(number)!.Task.Labels);
        Assert.Equal(before, tasks.Show(number)!.History.Count);
    }

    [Fact]
    public async Task Prod_waits_for_its_own_label_and_a_project_without_the_map_runs_nothing()
    {
        var (_, tasks, number, _, _, answer, _) = await SetupAsync(Verify("dev", "prod"), ["verified:dev"]);
        var repo = Path.Combine(_temp, "repo");
        var ran = 0;
        var none = new DeployedCheck(tasks, new GitClient(repo), new VerifyConfig { Environments = ["dev", "prod"] }, new DeployedReadStore(Path.Combine(_temp, "n.json")),
            (_, _) => { ran++; return Task.FromResult(answer()); });
        Assert.Empty(await none.RunAsync());
        Assert.Equal(0, ran);

        var both = new DeployedCheck(tasks, new GitClient(repo), Verify("dev", "prod"), new DeployedReadStore(Path.Combine(_temp, "b.json")), (_, _) => Task.FromResult(answer()));
        await both.RunAsync();

        Assert.Equal(["verified:dev", "deployed:prod"], tasks.Show(number)!.Task.Labels);
    }
}
