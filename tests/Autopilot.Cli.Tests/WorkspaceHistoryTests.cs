using System.Text.Json.Nodes;
using Autopilot.Core.Settings;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>The workspace folder is a git repository for the project settings only (ADR 0098).</summary>
[Collection(Autopilot.TestSupport.RunsAloneCollection.Name)] // it switches the history on for the whole test host
public sealed class WorkspaceHistoryTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly List<TestRepo> _repos = [];
    private string Ws => _temp.Combine("ws");

    public WorkspaceHistoryTests()
    {
        WorkspaceHistory.Enabled = true;
        WorkspaceHistory.Log = _ => { };
    }

    public void Dispose()
    {
        WorkspaceHistory.Log = null;
        WorkspaceHistory.Enabled = false;
        _temp.Dispose();
        foreach (var repo in _repos)
        {
            repo.Dispose();
        }
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", Ws], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<ProjectSettingsService> AddProjectAsync(string key)
    {
        var repo = await TestRepo.CreateAsync();
        _repos.Add(repo);
        Assert.Equal(0, (await RunAsync("project", "add", key, "--repo", repo.Root)).Exit);
        var settings = new ProjectSettingsService(repo.Root, Path.Combine(Ws, "projects", key));
        settings.Save(Change("""{"writablePaths":["src/**"]}"""));
        return settings;
    }

    private static JsonObject Change(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public async Task One_save_makes_one_commit_that_names_the_changed_keys()
    {
        var settings = await AddProjectAsync("shop");
        var history = new WorkspaceHistory(Ws);
        var before = history.List("shop", 50).Count;

        settings.Save(Change("""{"pool":{"concurrency":2},"gate":{"timeoutMinutes":45}}"""));

        var commits = history.List("shop", 50);
        Assert.Equal(before + 1, commits.Count);
        Assert.Equal("settings(shop): pool, gate", commits[0].Message);
        Assert.Equal(commits[0].Message, history.List(null, 1)[0].Message);
    }

    [Fact]
    public async Task A_save_that_changes_nothing_makes_no_commit()
    {
        var settings = await AddProjectAsync("shop");
        settings.Save(Change("""{"pool":{"concurrency":2}}"""));
        var history = new WorkspaceHistory(Ws);
        var before = history.List(null, 100).Count;

        settings.Save(Change("""{"pool":{"concurrency":2}}"""));

        Assert.Equal(before, history.List(null, 100).Count);
    }

    [Fact]
    public async Task A_token_like_value_is_refused_naming_the_key_and_nothing_is_written()
    {
        var settings = await AddProjectAsync("shop");
        var history = new WorkspaceHistory(Ws);
        var text = File.ReadAllText(settings.Path);
        var before = history.List(null, 100).Count;

        var ex = Assert.Throws<SettingsInvalidException>(() =>
            settings.Save(Change("""{"custom":{"note":"ghp_abcdefghijklmnopqrstuvwxyz0123456789"}}""")));

        Assert.Contains("custom.note", ex.Message);
        Assert.DoesNotContain("ghp_", ex.Message);
        Assert.Equal(text, File.ReadAllText(settings.Path));
        Assert.Equal(before, history.List(null, 100).Count);
    }

    [Fact]
    public async Task A_key_that_only_sounds_secret_and_a_folder_or_url_are_not_refused()
    {
        var settings = await AddProjectAsync("shop");

        settings.Save(Change("""{"custom":{"maxTokens":4000,"home":"C:\\Users\\me\\work","site":"https://example.com/a"}}"""));

        Assert.Equal("settings(shop): custom", new WorkspaceHistory(Ws).List("shop", 1)[0].Message);
    }

    [Fact]
    public void First_start_on_an_existing_workspace_makes_one_import_commit_and_leaves_backups_untracked()
    {
        var folder = Path.Combine(Ws, "projects", "old");
        Directory.CreateDirectory(Path.Combine(folder, "out"));
        File.WriteAllText(Path.Combine(folder, "autopilot.json"), "{}");
        File.WriteAllText(Path.Combine(folder, "autopilot.json.bak-before-x"), "{}");
        File.WriteAllText(Path.Combine(folder, "out", "run.log"), "x");
        File.WriteAllText(Path.Combine(Ws, "autopilot.db"), "x");

        var history = new WorkspaceHistory(Ws);
        history.EnsureAtStart();
        history.EnsureAtStart();

        var commits = history.List(null, 10);
        Assert.Single(commits);
        Assert.Equal("settings: initial import", commits[0].Message);
        Assert.True(File.Exists(Path.Combine(folder, "autopilot.json.bak-before-x")));
        using var repo = new LibGit2Sharp.Repository(Ws);
        var tracked = repo.Index.Select(e => e.Path).ToList();
        Assert.Equal(["projects/old/autopilot.json"], tracked);
        Assert.True(history.Status().Versioned);
    }

    [Fact]
    public async Task Restore_shows_the_diff_without_yes_and_writes_a_new_commit_with_yes()
    {
        var settings = await AddProjectAsync("shop");
        settings.Save(Change("""{"pool":{"concurrency":2}}"""));
        var history = new WorkspaceHistory(Ws);
        var old = history.List("shop", 1)[0];
        settings.Save(Change("""{"pool":{"concurrency":3}}"""));
        var count = history.List("shop", 50).Count;

        var dry = await RunAsync("workspace", "restore", old.ShortHash, "--project", "shop");

        Assert.Equal(0, dry.Exit);
        Assert.Contains("-    \"concurrency\": 3", dry.Out.Replace("\r", ""));
        Assert.Equal(count, history.List("shop", 50).Count);
        Assert.Equal(3, settings.Read().Config.Pool.Concurrency);

        var done = await RunAsync("workspace", "restore", old.ShortHash, "--project", "shop", "--yes");

        Assert.Equal(0, done.Exit);
        Assert.Equal(2, settings.Read().Config.Pool.Concurrency);
        var commits = history.List("shop", 50);
        Assert.Equal(count + 1, commits.Count);
        Assert.Equal($"settings(shop): restore {old.ShortHash}", commits[0].Message);
    }

    [Fact]
    public async Task History_lists_the_commits_of_a_project()
    {
        var settings = await AddProjectAsync("shop");
        settings.Save(Change("""{"pool":{"concurrency":2}}"""));

        var result = await RunAsync("workspace", "history", "--project", "shop", "--limit", "1");

        Assert.Equal(0, result.Exit);
        Assert.Contains("settings(shop): pool", result.Out);
        Assert.Single(result.Out.Trim().Split('\n'));
    }

    [Fact]
    public async Task When_the_history_cannot_be_written_the_settings_are_still_saved_and_the_status_says_why()
    {
        var settings = await AddProjectAsync("shop");
        TempFolder.DeleteDirectory(Path.Combine(Ws, ".git"));
        File.WriteAllText(Path.Combine(Ws, ".git"), "this is not a repository");

        settings.Save(Change("""{"pool":{"concurrency":4}}"""));

        Assert.Equal(4, settings.Read().Config.Pool.Concurrency);
        var status = new WorkspaceHistory(Ws).Status();
        Assert.False(status.Versioned);
        Assert.False(string.IsNullOrWhiteSpace(status.Reason));
    }

    [Fact]
    public async Task A_rename_is_one_commit_and_the_history_of_the_new_key_goes_back_before_it()
    {
        var settings = await AddProjectAsync("shop");
        settings.Save(Change("""{"pool":{"concurrency":2}}"""));

        var rename = await RunAsync("project", "rename", "shop", "store", "--yes");

        Assert.Equal(0, rename.Exit);
        var history = new WorkspaceHistory(Ws);
        Assert.Equal("settings: rename shop to store", history.List(null, 1)[0].Message);
        var forNew = history.List("store", 50).Select(c => c.Message).ToList();
        Assert.Contains("settings(shop): pool", forNew);
    }
}
