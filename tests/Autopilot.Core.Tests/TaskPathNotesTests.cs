using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Paths;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>Task 821: Paths lines with notes in parentheses are read and written as real globs.</summary>
public sealed class TaskPathNotesTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly LocalTaskService _tasks;

    public TaskPathNotesTests()
    {
        _tasks = new LocalTaskService(new Workspace.Workspace(Path.Combine(_temp, "ws")), "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public void A_note_that_lists_files_is_read_as_those_files_and_its_commas_do_not_split_the_line()
    {
        var paths = PoolTaskHints.PathsFrom("Do it.\nPaths: src/X (a.cs, b.cs), tests/**");

        Assert.Equal(["src/X/a.cs", "src/X/b.cs", "tests/**"], paths);
        Assert.DoesNotContain(paths, p => p.IndexOfAny(['(', ')', ' ']) >= 0);
    }

    [Fact]
    public void A_note_in_words_is_read_as_the_folder_and_everything_under_it()
    {
        var paths = PoolTaskHints.PathsFrom(
            "Paths: src/Autopilot.Core/Config (IntakeConfig.cs, ConfigLoader.cs), src/Autopilot.Web (task page, gate result, Settings), tests/**");

        Assert.Equal(
            ["src/Autopilot.Core/Config/IntakeConfig.cs", "src/Autopilot.Core/Config/ConfigLoader.cs", "src/Autopilot.Web", "src/Autopilot.Web/**", "tests/**"],
            paths);
        Assert.True(GlobMatcher.IsMatch("src/Autopilot.Core/Config/IntakeConfig.cs", paths));
        Assert.True(GlobMatcher.IsMatch("src/Autopilot.Web/IntakeOperations.cs", paths));
        Assert.True(GlobMatcher.IsMatch("src/Autopilot.Web/wwwroot/js/intakepanel.js", paths));
        Assert.False(GlobMatcher.IsMatch("docs/GITHUB-INTAKE.md", paths));
        Assert.False(GlobMatcher.IsMatch("src/Autopilot.Core/Config/Other.cs", paths));
    }

    [Theory]
    [InlineData("Paths: src/Billing/**, tests/Billing.Tests/**", new[] { "src/Billing/**", "tests/Billing.Tests/**" })]
    [InlineData("Paths: `src/A/*.cs`; docs/x.md", new[] { "src/A/*.cs", "docs/x.md" })]
    [InlineData("Paths: tests/** for the new tests, src/A/** (all of it)", new[] { "tests/**", "src/A/**" })]
    [InlineData("Paths: src/X (a.cs, b.cs", new[] { "src/X/a.cs", "src/X/b.cs" })]
    [InlineData("Paths: (no paths yet)", new string[0])]
    public void Plain_globs_stay_as_they_are_and_free_text_is_dropped(string body, string[] expected)
    {
        Assert.Equal(expected, PoolTaskHints.PathsFrom(body));
    }

    [Fact]
    public void A_split_writes_a_paths_line_of_real_globs_that_allows_the_files_the_note_named()
    {
        var parent = _tasks.Add("Big task");
        var split = new TaskSplit(_tasks, new PoolService(new Workspace.Workspace(Path.Combine(_temp, "ws")), "demo"));

        var result = split.Split(parent.Number, [new("Part", "Do it.", [], ["src/X (a.cs, b.cs)", "src/Web (Settings page)", "tests/**"])]);

        Assert.True(result.Success);
        var body = result.Children[0].Body;
        Assert.Contains("Paths: src/X/a.cs, src/X/b.cs, src/Web, src/Web/**, tests/**", body, StringComparison.Ordinal);
        var allowed = PoolTaskHints.PathsFrom(body);
        Assert.True(GlobMatcher.IsMatch("src/X/a.cs", allowed));
        Assert.True(GlobMatcher.IsMatch("src/Web/Pages/Settings.cshtml", allowed));
        Assert.False(GlobMatcher.IsMatch("src/X/c.cs", allowed));
    }

    [Fact]
    public async Task A_budget_end_split_rewrites_the_paths_line_of_each_subtask_as_globs()
    {
        var store = new TriageStore(Path.Combine(_temp, "repo"), Path.Combine(_temp, "data"));
        var tasks = new PipelinePoolTasks(null!, new LocalTaskWorkItemSource(_tasks, store), store, _tasks, null!, new AutopilotConfig(), null);
        var parent = _tasks.Add("Big task");

        var ids = await tasks.SplitAsync(parent.Id, [new BudgetSubtask("Part", "Do it.\nPaths: src/X (a.cs, b.cs), tests/**\nThen check.")], default);

        var child = Assert.Single(ids!);
        Assert.True(LocalTaskService.TryParseNumber(child, out var number));
        var body = _tasks.Get(number)!.Body;
        Assert.Contains("Paths: src/X/a.cs, src/X/b.cs, tests/**", body, StringComparison.Ordinal);
        Assert.DoesNotContain("(a.cs", body, StringComparison.Ordinal);
        Assert.Contains("Then check.", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_split_prompts_say_that_paths_are_globs_only()
    {
        Assert.Contains("comma-separated globs only", ClaudePoolMaster.BudgetEndPrompt, StringComparison.Ordinal);
        Assert.Contains("no notes, parentheses or free text", ClaudePoolMaster.BudgetEndPrompt, StringComparison.Ordinal);
        Assert.Contains("Each path is one glob only", SplitProposer.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("no notes, parentheses or free text", SplitProposer.SystemPrompt, StringComparison.Ordinal);
    }
}
