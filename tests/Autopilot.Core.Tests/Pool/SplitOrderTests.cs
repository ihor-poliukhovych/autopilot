using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Local;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>Subtasks of a split that change one file run one after the other.</summary>
public sealed class SplitOrderTests : IDisposable
{
    private const string Shared = "src/Autopilot.Core/Local/GateReport.cs";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly LocalTaskService _local;
    private readonly PipelinePoolTasks _tasks;
    private readonly int _parent;

    public SplitOrderTests()
    {
        _local = new LocalTaskService(new Workspace.Workspace(Path.Combine(_temp, "ws")), "demo");
        var triage = new TriageStore(Path.Combine(_temp, "project"));
        _tasks = new PipelinePoolTasks(null!, new LocalTaskWorkItemSource(_local, triage), triage, _local, null!, new AutopilotConfig(), null);
        _parent = _local.Add("Big task").Number;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static BudgetSubtask Part(string title, string[] files, params int[] after) => new(title, "Do the " + title + ".", files, after);

    private async Task<(IReadOnlyList<string> Ids, List<IReadOnlyList<string>> Depends)> SplitAsync(params BudgetSubtask[] subtasks)
    {
        var ids = (await _tasks.SplitAsync(_parent.ToString(System.Globalization.CultureInfo.InvariantCulture), subtasks, default))!;
        var depends = new List<IReadOnlyList<string>>();
        foreach (var id in ids)
        {
            depends.Add((await _tasks.DescribeAsync(id, default))!.DependsOn);
        }

        return (ids, depends);
    }

    [Fact]
    public async Task A_child_that_shares_a_file_waits_for_the_earlier_one_and_the_others_stay_parallel()
    {
        var (ids, depends) = await SplitAsync(
            Part("first", [Shared]),
            Part("second", ["src/B.cs", Shared]),
            Part("third", ["src/C.cs"]));

        Assert.Empty(depends[0]);
        Assert.Equal([ids[0]], depends[1]);
        Assert.Empty(depends[2]);
        // The expected files order the children but do not limit what they may change.
        Assert.Empty(PoolTaskHints.PathsFrom((await _tasks.DescribeAsync(ids[1], default))!.Body));
    }

    [Fact]
    public async Task Children_with_no_shared_file_get_no_depends_on()
    {
        var (_, depends) = await SplitAsync(Part("first", ["src/A.cs"]), Part("second", ["src/B.cs"]), Part("third", []));

        Assert.All(depends, Assert.Empty);
    }

    [Fact]
    public async Task A_dependency_from_the_masters_answer_is_kept_once_and_a_later_or_unknown_number_is_ignored()
    {
        var (ids, depends) = await SplitAsync(
            Part("first", [Shared], 2, 0, 9),
            Part("second", [Shared], 1, 1),
            Part("third", ["src/C.cs"], 2));

        Assert.Empty(depends[0]);
        Assert.Equal([ids[0]], depends[1]);
        Assert.Equal([ids[1]], depends[2]);
    }

    [Fact]
    public void A_Paths_line_in_the_text_counts_as_the_files_of_a_child()
    {
        var order = SplitOrder.Dependencies([new BudgetSubtask("a", "Do it.\nPaths: src/Local/**"), Part("b", ["src/Local/GateReport.cs"])]);

        Assert.Equal([0], order[1]);
    }
}
