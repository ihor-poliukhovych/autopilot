using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0289: the look of the intake run, when no pool runs, also keeps auto-merge bound to the judged commit.</summary>
public sealed class IntakeAutoMergeGuardTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Fact]
    public async Task The_intake_look_switches_auto_merge_off_when_the_head_is_not_the_judged_commit()
    {
        using var repo = await TestRepo.CreateAsync();
        var remote = await ProcessRunner.RunAsync("git", ["remote", "add", "origin", "https://github.com/acme/widgets.git"], repo.Root);
        Assert.True(remote.Succeeded, remote.Output);
        var context = new CliContext(TextReader.Null, new StringWriter(), new StringWriter()) { DoctorChecksTools = false };
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "demo", "--repo", repo.Root, "--workspace", _temp.Combine("ws")], context));
        var workspace = new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var task = tasks.Add("Add the thing");
        new RunStore(workspace, "demo").Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", $"autopilot/{task.Number}", "https://github.com/acme/widgets/pull/7",
            new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        var store = new AutoMergeStore(workspace.ProjectFolder("demo"));
        store.Set(task.Id, new AutoMergeDecision(true, "auto-merge on", "aaaaaaaaaaaa1111"));
        var calls = new List<string>();
        var target = new ProjectTarget(repo.Root, workspace.ProjectFolder("demo"), new ProjectRegistry(workspace).Get("demo"), workspace);

        await IntakeConflictCheck.RunAsync(target, ConfigLoader.Load(target.RepoRoot, target.DataFolder), new PoolStateStore(workspace, "demo"), new PoolService(workspace, "demo"),
            TimeProvider.System, default, (file, arguments, _, _, _, _) =>
            {
                var list = arguments.ToList();
                calls.Add($"{file} {string.Join(' ', list)}");
                var output = list[1] == "list"
                    ? """[{"title":"x","url":"https://github.com/acme/widgets/pull/7","state":"OPEN","headRefName":"autopilot/1","headRefOid":"bbbbbbbbbbbb2222","isCrossRepository":false,"autoMergeRequest":{}}]"""
                    : string.Empty;
                return Task.FromResult(new ProcessResult(0, output, string.Empty, output, false, TimeSpan.Zero));
            });

        Assert.Contains("gh pr merge https://github.com/acme/widgets/pull/7 --disable-auto", calls);
        Assert.False(store.Get(task.Id)!.On);
    }
}
