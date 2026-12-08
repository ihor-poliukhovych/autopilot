using Autopilot.Core.Config;
using Autopilot.Core.Onboarding;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Onboarding;

/// <summary>ADR 0105: the stored auto setup, its undo and its rerun, in a temp workspace. The real workspace is never touched.</summary>
public sealed class ProjectAutoSetupRunnerTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly ProjectRegistry _registry;
    private readonly string _repo;
    private readonly string _data;

    public ProjectAutoSetupRunnerTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        File.WriteAllText(Path.Combine(_repo, "CLAUDE.md"), "Write tests first.");
        _registry = new ProjectRegistry(new Workspace.Workspace(Path.Combine(_temp, "ws")));
        _registry.Add(new NewProject("demo", _repo, SettingsJson: "{\"other\":1}"));
        _data = _registry.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(new AutopilotConfig(), _repo, _data);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private AutopilotConfig Config() => ConfigLoader.Load(_repo, _data);

    [Fact]
    public async Task A_run_saves_the_config_and_keeps_the_record_beside_other_settings()
    {
        var record = await ProjectAutoSetupRunner.RunAsync(_registry, "demo", CancellationToken.None);

        Assert.Equal(RepoAssets.Rules, Config().RepoAssets);
        Assert.Equal(RepoAssets.None, record.Before.RepoAssets);
        var project = _registry.Get("demo")!;
        Assert.Contains("\"other\":1", project.SettingsJson);
        Assert.Equal(record.Decisions.Count, ProjectAutoSetupRunner.Read(project)!.Decisions.Count);
    }

    [Fact]
    public async Task Undo_puts_back_the_values_and_removes_the_record()
    {
        await ProjectAutoSetupRunner.RunAsync(_registry, "demo", CancellationToken.None);

        ProjectAutoSetupRunner.Undo(_registry, "demo");

        Assert.Equal(RepoAssets.None, Config().RepoAssets);
        Assert.Null(ProjectAutoSetupRunner.Read(_registry.Get("demo")!));
    }

    [Fact]
    public async Task Undo_leaves_a_value_a_person_changed_since()
    {
        await ProjectAutoSetupRunner.RunAsync(_registry, "demo", CancellationToken.None);
        ConfigLoader.Save(Config() with { RepoAssets = RepoAssets.RulesAndSkills }, _repo, _data);

        ProjectAutoSetupRunner.Undo(_registry, "demo");

        Assert.Equal(RepoAssets.RulesAndSkills, Config().RepoAssets);
    }

    [Fact]
    public async Task A_rerun_starts_from_the_values_before_the_first_run()
    {
        await ProjectAutoSetupRunner.RunAsync(_registry, "demo", CancellationToken.None);

        var second = await ProjectAutoSetupRunner.RunAsync(_registry, "demo", CancellationToken.None);

        Assert.Equal(RepoAssets.None, second.Before.RepoAssets);
        Assert.Equal(AutoSetupOutcomes.Applied, second.DecisionFor(ProjectAutoSetup.RepoAssetsItem)!.Outcome);
    }

    [Fact]
    public async Task Ok_marks_the_summary_read()
    {
        await ProjectAutoSetupRunner.RunAsync(_registry, "demo", CancellationToken.None);

        ProjectAutoSetupRunner.Acknowledge(_registry, "demo");

        Assert.True(ProjectAutoSetupRunner.Read(_registry.Get("demo")!)!.Acknowledged);
    }

    [Fact]
    public void Undo_without_a_run_says_so()
    {
        var ex = Assert.Throws<WorkspaceException>(() => ProjectAutoSetupRunner.Undo(_registry, "demo"));
        Assert.Contains("no auto setup", ex.Message);
    }
}
