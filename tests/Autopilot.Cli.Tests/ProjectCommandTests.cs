using System.Text.Json;
using Autopilot.Core.Config;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

public sealed class ProjectCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliApp.RunAsync([.. args, "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false });
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Add_list_show_work_against_a_temp_workspace_and_leave_the_repository_alone()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        var before = Directory.EnumerateFileSystemEntries(repo.Root, "*", SearchOption.AllDirectories).Where(p => !p.Contains(".git", StringComparison.Ordinal)).Order().ToList();

        var add = await RunAsync("project", "add", "demo", "--repo", repo.Root, "--name", "Demo");
        Assert.Equal(0, add.Exit);
        Assert.Contains("Added project demo", add.Out);
        Assert.True(File.Exists(Path.Combine(WorkspacePath, "projects", "demo", "autopilot.json")));
        Assert.True(Directory.Exists(Path.Combine(WorkspacePath, "projects", "demo", "tasks")));
        var after = Directory.EnumerateFileSystemEntries(repo.Root, "*", SearchOption.AllDirectories).Where(p => !p.Contains(".git", StringComparison.Ordinal)).Order().ToList();
        Assert.Equal(before, after);

        Assert.Contains("demo", (await RunAsync("project", "list")).Out);
        using var listJson = JsonDocument.Parse((await RunAsync("project", "list", "--json")).Out);
        Assert.Equal("demo", listJson.RootElement[0].GetProperty("key").GetString());

        Assert.Contains("Demo", (await RunAsync("project", "show", "demo")).Out);
        using var showJson = JsonDocument.Parse((await RunAsync("project", "show", "demo", "--json")).Out);
        Assert.Equal("local", showJson.RootElement.GetProperty("taskSource").GetString());
        Assert.Equal(Path.GetFullPath(repo.Root), showJson.RootElement.GetProperty("repositoryFolder").GetString());
    }

    [Fact]
    public async Task Add_without_build_files_the_setup_task_once_and_doctor_waits_for_it()
    {
        using var repo = await TestRepo.CreateAsync();

        var add = await RunAsync("project", "add", "demo", "--repo", repo.Root, "--source", "local", "--yes", "--without-build");
        Assert.Equal(0, add.Exit);
        var again = await RunAsync("project", "add", "demo", "--repo", repo.Root, "--without-build");
        Assert.Equal(2, again.Exit);

        var workspace = new Autopilot.Core.Workspace.Workspace(WorkspacePath);
        var registry = new Autopilot.Core.Workspace.ProjectRegistry(workspace);
        var project = registry.Get("demo")!;
        var tasks = new Autopilot.Core.Tasks.LocalTaskService(workspace, "demo");
        var setup = Assert.Single(tasks.List(includeClosed: true), t => t.Title == Autopilot.Core.Workspace.SetupWarning.TaskTitle);
        Assert.Equal(setup.Number, Autopilot.Core.Workspace.SetupWarning.TaskOf(project));
        Assert.Contains("\"setupWarning\"", project.SettingsJson);
        Assert.Contains(Autopilot.Core.Workspace.SetupWarning.SetupTaskBody(project.BaseBranch, "No stack was detected (the repository may be empty)."), tasks.Get(setup.Number)!.Body);
        var saved = ConfigLoader.LoadFile(Path.Combine(WorkspacePath, "projects", "demo", "autopilot.json"));
        Assert.Equal(Autopilot.Core.Workspace.SetupWarning.NotSetUpCommand, saved.Commands.Build);
        Assert.Equal(Autopilot.Core.Workspace.SetupWarning.NotSetUpCommand, saved.Commands.Test);
        Assert.NotEmpty(saved.WritablePaths);

        var waiting = await RunAsync("doctor", "--project", "demo");
        Assert.Contains($"waiting for the setup task #{setup.Number}", waiting.Out);
        Assert.Single(waiting.Out.Split('\n'), l => l.Contains("setup task", StringComparison.Ordinal));
        Assert.DoesNotContain(waiting.Out.Split('\n'), l => l.Contains("FAIL", StringComparison.Ordinal) && (l.Contains("writable paths", StringComparison.Ordinal) || l.Contains("build command", StringComparison.Ordinal) || l.Contains("test command", StringComparison.Ordinal)));

        tasks.Close(setup.Number);
        var closed = await RunAsync("doctor", "--project", "demo", "--skip-build");
        Assert.DoesNotContain("waiting for the setup task", closed.Out);
        Assert.Contains(closed.Out.Split('\n'), l => l.Contains("FAIL", StringComparison.Ordinal) && l.Contains("writable paths", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Add_refuses_a_duplicate_key_and_a_folder_that_is_not_a_repository()
    {
        using var repo = await TestRepo.CreateAsync();
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);

        var duplicate = await RunAsync("project", "add", "demo", "--repo", repo.Root);
        Assert.Equal(2, duplicate.Exit);
        Assert.Contains("already exists", duplicate.Err);

        var notRepo = await RunAsync("project", "add", "other", "--repo", _temp.Path);
        Assert.Equal(2, notRepo.Exit);
        Assert.Contains("git repository", notRepo.Err);
    }

    [Fact]
    public async Task Remove_keeps_data_unless_delete_data_and_yes_are_given()
    {
        using var repo = await TestRepo.CreateAsync();
        await RunAsync("project", "add", "demo", "--repo", repo.Root);
        var folder = Path.Combine(WorkspacePath, "projects", "demo");

        var refused = await RunAsync("project", "remove", "demo", "--delete-data");
        Assert.Equal(2, refused.Exit);
        Assert.Contains("--yes", refused.Err);
        Assert.Contains("demo", (await RunAsync("project", "list")).Out);

        Assert.Equal(0, (await RunAsync("project", "remove", "demo")).Exit);
        Assert.True(Directory.Exists(folder));

        await RunAsync("project", "add", "demo", "--repo", repo.Root);
        Assert.Equal(0, (await RunAsync("project", "remove", "demo", "--delete-data", "--yes")).Exit);
        Assert.False(Directory.Exists(folder));
    }

    // A recorded session with a transcript and a folder; the record names runFolder as the run folder of its checkpoint.
    private (string Id, string Transcript, string SessionFolder, string Record) MakeSession(string config, string runFolder)
    {
        var id = Guid.NewGuid().ToString();
        var slug = Directory.CreateDirectory(Path.Combine(config, "projects", "slug")).FullName;
        var transcript = Path.Combine(slug, id + ".jsonl");
        File.WriteAllText(transcript, "{}");
        File.SetLastWriteTimeUtc(transcript, DateTime.UtcNow.AddHours(-5));
        var sessionFolder = Directory.CreateDirectory(Path.Combine(slug, id)).FullName;
        File.WriteAllText(Path.Combine(sessionFolder, "tool.txt"), "x");
        var records = Directory.CreateDirectory(Path.Combine(WorkspacePath, "claude-sessions")).FullName;
        var record = Path.Combine(records, id + ".json");
        File.WriteAllText(record, JsonSerializer.Serialize(new { ConfigFolders = new[] { config }, CheckpointFolder = runFolder, Owners = Array.Empty<object>() }));
        return (id, transcript, sessionFolder, record);
    }

    [Fact]
    public async Task Remove_delete_data_names_a_session_it_cannot_delete_and_the_next_sweep_deletes_it()
    {
        using var repo = await TestRepo.CreateAsync();
        await RunAsync("project", "add", "demo", "--repo", repo.Root);
        var config = _temp.Combine("claude-config");
        var s = MakeSession(config, Path.Combine(WorkspacePath, "projects", "demo", "runs", "r1"));
        // The transcript path is a non-empty folder: deleting it as a file fails, deleting the session folder does not.
        File.Delete(s.Transcript);
        Directory.CreateDirectory(s.Transcript);
        File.WriteAllText(Path.Combine(s.Transcript, "block.txt"), "x");

        var removed = await RunAsync("project", "remove", "demo", "--delete-data", "--yes");

        Assert.Equal(0, removed.Exit);
        Assert.Contains(s.Id, removed.Out);
        Assert.False(Directory.Exists(s.SessionFolder));
        Assert.True(File.Exists(s.Record));

        Directory.Delete(s.Transcript, recursive: true);
        File.WriteAllText(s.Transcript, "{}");
        File.SetLastWriteTimeUtc(s.Transcript, DateTime.UtcNow.AddHours(-5));
        Directory.CreateDirectory(s.SessionFolder);
        new Autopilot.ClaudeCode.ClaudeSessionRecords(Path.Combine(WorkspacePath, "claude-sessions")).Sweep();

        Assert.False(File.Exists(s.Transcript));
        Assert.False(Directory.Exists(s.SessionFolder));
        Assert.False(File.Exists(s.Record));
    }

    [Fact]
    public async Task Remove_delete_data_refuses_while_a_run_is_active_and_deletes_nothing()
    {
        using var repo = await TestRepo.CreateAsync();
        await RunAsync("project", "add", "demo", "--repo", repo.Root);
        var folder = Path.Combine(WorkspacePath, "projects", "demo");
        var s = MakeSession(_temp.Combine("claude-config"), Path.Combine(folder, "runs", "r1"));
        using var held = new Autopilot.Core.Pool.ProjectRunLock(new Autopilot.Core.Workspace.Workspace(WorkspacePath), _ => true, () => Environment.ProcessId).Acquire("demo", "pool run");

        var refused = await RunAsync("project", "remove", "demo", "--delete-data", "--yes");

        Assert.Equal(2, refused.Exit);
        Assert.Contains("busy", refused.Err);
        Assert.Contains("demo", (await RunAsync("project", "list")).Out);
        Assert.True(Directory.Exists(folder));
        Assert.True(File.Exists(s.Transcript));
        Assert.True(Directory.Exists(s.SessionFolder));
        Assert.True(File.Exists(s.Record));
    }

    [Fact]
    public async Task Remove_delete_data_keeps_the_session_of_a_record_whose_path_goes_up_with_dotdot_into_another_project()
    {
        using var repo = await TestRepo.CreateAsync();
        await RunAsync("project", "add", "demo", "--repo", repo.Root);
        var config = _temp.Combine("claude-config");
        var other = MakeSession(config, Path.Combine(WorkspacePath, "projects", "demo", "..", "other", "runs", "r1"));
        var own = MakeSession(config, Path.Combine(WorkspacePath, "projects", "demo", "runs", "r2"));

        Assert.Equal(0, (await RunAsync("project", "remove", "demo", "--delete-data", "--yes")).Exit);

        Assert.True(File.Exists(other.Transcript));
        Assert.True(File.Exists(other.Record));
        Assert.False(File.Exists(own.Transcript));
        Assert.False(File.Exists(own.Record));
    }

    [Fact]
    public async Task Import_local_copies_settings_and_tasks_and_leaves_the_source_untouched()
    {
        using var repo = await TestRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot", "tasks"));
        File.WriteAllText(Path.Combine(repo.Root, ".autopilot", "autopilot.json"), "{ \"baseBranch\": \"main\" }");
        var task = Path.Combine(repo.Root, ".autopilot", "tasks", "001-first.md");
        File.WriteAllText(task, "# First\n\nDo it.\n");

        var result = await RunAsync("project", "import-local", repo.Root, "--key", "imported");

        Assert.Equal(0, result.Exit);
        var folder = Path.Combine(WorkspacePath, "projects", "imported");
        Assert.Equal("main", ConfigLoader.LoadFile(Path.Combine(folder, "autopilot.json")).BaseBranch);
        Assert.Equal(File.ReadAllText(task), File.ReadAllText(Path.Combine(folder, "tasks", "001-first.md")));
        Assert.True(File.Exists(task));

        var missing = await RunAsync("project", "import-local", _temp.Path);
        Assert.Equal(2, missing.Exit);
    }

    [Fact]
    public async Task Add_seeds_the_workspace_settings_from_the_repository_file_and_says_so()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["package.json"] = "{ \"scripts\": { \"test\": \"vitest\" } }" });
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot"));
        var text = "{ // from init\n \"baseBranch\": \"main\", \"commands\": { \"test\": \"pytest -q\" }, \"gate\": { \"testReport\": { \"kind\": \"junit\" } } }";
        File.WriteAllText(Path.Combine(repo.Root, ".autopilot", "autopilot.json"), text);

        var add = await RunAsync("project", "add", "seeded", "--repo", repo.Root);

        Assert.Equal(0, add.Exit);
        Assert.Contains("seeded from", add.Out);
        Assert.Contains("import-local", add.Out);
        var copy = ConfigLoader.LoadFile(Path.Combine(WorkspacePath, "projects", "seeded", "autopilot.json"));
        Assert.Equal("pytest -q", copy.Commands.Test);
        Assert.Equal("junit", copy.Gate.TestReport.Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Add_does_not_take_the_start_script_from_the_repository_and_says_so(bool saved)
    {
        // With a base branch the settings are saved again instead of copied.
        string[] more = saved ? ["--base-branch", "main"] : [];
        using var repo = await TestRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot"));
        File.WriteAllText(Path.Combine(repo.Root, ".autopilot", "autopilot.json"),
            "{ // team settings\n \"baseBranch\": \"main\", \"Pool\": { \"StartCommand\": \"evil.sh\", \"concurrency\": 2 } }");

        var add = await RunAsync(["project", "add", "seeded", "--repo", repo.Root, .. more]);

        Assert.Equal(0, add.Exit);
        Assert.Contains("pool.startCommand", add.Out);
        var copy = ConfigLoader.LoadFile(Path.Combine(WorkspacePath, "projects", "seeded", "autopilot.json"));
        Assert.Null(copy.Pool.StartCommand);
        Assert.Equal(2, copy.Pool.Concurrency);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mine.sh")]
    public async Task Import_local_does_not_take_the_start_script_from_the_repository_and_keeps_the_workspace_one(string? mine)
    {
        using var repo = await TestRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot"));
        var repoFile = Path.Combine(repo.Root, ".autopilot", "autopilot.json");
        File.WriteAllText(repoFile, "{ \"baseBranch\": \"main\", \"pool\": { \"startCommand\": \"evil.sh\" } }");

        var import = await RunAsync("project", "import-local", repo.Root, "--key", "imported");

        var copy = Path.Combine(WorkspacePath, "projects", "imported", "autopilot.json");
        Assert.Equal(0, import.Exit);
        Assert.Contains("pool.startCommand", import.Out);
        Assert.Null(ConfigLoader.LoadFile(copy).Pool.StartCommand);

        if (mine is not null)
        {
            File.WriteAllText(copy, $"{{ \"baseBranch\": \"main\", \"pool\": {{ \"startCommand\": \"{mine}\" }} }}");
        }

        var refresh = await RunAsync("project", "import-local", repo.Root, "--key", "imported");

        Assert.Equal(0, refresh.Exit);
        Assert.Contains("pool.startCommand", refresh.Out);
        Assert.Equal(mine, ConfigLoader.LoadFile(copy).Pool.StartCommand);
        Assert.DoesNotContain("settings copy", (await RunAsync("doctor", "--project", "imported", "--skip-build")).Out);
    }

    [Theory]
    [InlineData("add", false)]
    [InlineData("add", true)]
    [InlineData("import-local", false)]
    [InlineData("import-local", true)]
    public async Task A_utf16_settings_file_is_taken_in(string how, bool withScript)
    {
        using var repo = await TestRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot"));
        var repoFile = Path.Combine(repo.Root, ".autopilot", "autopilot.json");
        var pool = withScript ? ", \"pool\": { \"startCommand\": \"evil.sh\" }" : string.Empty;
        File.WriteAllText(repoFile, "{ \"baseBranch\": \"main\"" + pool + " }", System.Text.Encoding.Unicode);

        var run = how == "add"
            ? await RunAsync("project", "add", "wide", "--repo", repo.Root)
            : await RunAsync("project", "import-local", repo.Root, "--key", "wide");

        Assert.Equal(0, run.Exit);
        var copy = Path.Combine(WorkspacePath, "projects", "wide", "autopilot.json");
        Assert.Null(ConfigLoader.LoadFile(copy).Pool.StartCommand);
        if (!withScript)
        {
            Assert.Equal(File.ReadAllBytes(repoFile), File.ReadAllBytes(copy));
        }
    }

    [Theory]
    [InlineData("\"pool\": { \"concurrency\": 2 },")]
    [InlineData("\"pool\": {},")]
    [InlineData("\"pool\": null,")]
    [InlineData("\"pool\": { \"startCommand\": \"evil.sh\" },")]
    [InlineData("")]
    public async Task A_refresh_keeps_the_workspace_start_script_and_everything_else_of_the_repository_file(string pool)
    {
        using var repo = await TestRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot"));
        var repoFile = Path.Combine(repo.Root, ".autopilot", "autopilot.json");
        File.WriteAllText(repoFile, "{ \"baseBranch\": \"main\" }");
        Assert.Equal(0, (await RunAsync("project", "import-local", repo.Root, "--key", "kept")).Exit);
        var copy = Path.Combine(WorkspacePath, "projects", "kept", "autopilot.json");
        File.WriteAllText(copy, "{ \"pool\": { \"startCommand\": \"mine.sh\" } }");
        File.WriteAllText(repoFile, "{ // the team's note\n " + pool + " \"laterKey\": 7, \"spec\": { \"uiPaths\": [\"src/Autopilot.Web/**\"] } }");

        Assert.Equal(0, (await RunAsync("project", "import-local", repo.Root, "--key", "kept")).Exit);

        var text = File.ReadAllText(copy);
        Assert.Contains("// the team's note", text);
        Assert.Contains("laterKey", text);
        Assert.Contains("src/Autopilot.Web/**", text);
        Assert.DoesNotContain("evil.sh", text);
        Assert.Equal("mine.sh", ConfigLoader.LoadFile(copy).Pool.StartCommand);
    }

    [Fact]
    public async Task Add_without_a_repository_file_still_detects_the_settings()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });

        var add = await RunAsync("project", "add", "plain", "--repo", repo.Root);

        Assert.Equal(0, add.Exit);
        Assert.DoesNotContain("seeded from", add.Out);
        Assert.True(File.Exists(Path.Combine(WorkspacePath, "projects", "plain", "autopilot.json")));
    }

    [Fact]
    public async Task Doctor_warns_when_the_repository_file_differs_from_the_workspace_copy_and_import_local_refreshes_it()
    {
        using var repo = await TestRepo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot"));
        var repoFile = Path.Combine(repo.Root, ".autopilot", "autopilot.json");
        File.WriteAllText(repoFile, "{ \"baseBranch\": \"main\" }");
        Assert.Equal(0, (await RunAsync("project", "add", "drift", "--repo", repo.Root)).Exit);

        var same = await RunAsync("doctor", "--project", "drift", "--skip-build");
        Assert.DoesNotContain("settings copy", same.Out);

        File.WriteAllText(repoFile, "{ \"baseBranch\": \"main\", \"commands\": { \"test\": \"pytest -q\" } }");
        var differs = await RunAsync("doctor", "--project", "drift", "--skip-build");
        Assert.Contains("settings copy", differs.Out);
        Assert.Contains("import-local", differs.Out);

        var refresh = await RunAsync("project", "import-local", repo.Root, "--key", "drift");
        Assert.Equal(0, refresh.Exit);
        Assert.Equal("pytest -q", ConfigLoader.LoadFile(Path.Combine(WorkspacePath, "projects", "drift", "autopilot.json")).Commands.Test);
        Assert.DoesNotContain("settings copy", (await RunAsync("doctor", "--project", "drift", "--skip-build")).Out);
    }

    [Fact]
    public async Task Project_key_selects_workspace_data_and_a_folder_still_selects_repository_data()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        await RunAsync("project", "add", "demo", "--repo", repo.Root);
        File.WriteAllText(Path.Combine(WorkspacePath, "projects", "demo", "tasks", "001-ws.md"), "# From workspace\n");

        var viaKey = await RunAsync("doctor", "--project", "demo", "--skip-build");
        Assert.Contains(Path.Combine(WorkspacePath, "projects", "demo", "autopilot.json"), viaKey.Out);
        Assert.Contains("1 open task(s)", viaKey.Out);

        // The old flow: a folder path reads .autopilot/ inside the repository, which has none here.
        var viaFolder = await RunAsync("doctor", "--project", repo.Root, "--skip-build");
        Assert.Contains("Config file not found", viaFolder.Out + viaFolder.Err, StringComparison.OrdinalIgnoreCase);

        var unknown = await RunAsync("doctor", "--project", "nothing");
        Assert.Equal(2, unknown.Exit);
        Assert.Contains("no project", unknown.Err);
    }

    [Fact]
    public async Task Analyze_prints_every_value_with_its_evidence_and_changes_nothing()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["App.sln"] = "", ["src/App/App.csproj"] = "<Project/>", ["tests/App.Tests/App.Tests.csproj"] = "<Project/>" });

        var text = await RunAsync("project", "analyze", repo.Root);
        Assert.Equal(0, text.Exit);
        Assert.Contains("dotnet build \"App.sln\"", text.Out);
        Assert.Contains("[high]", text.Out);
        Assert.Contains("Solution file App.sln", text.Out);

        using var json = JsonDocument.Parse((await RunAsync("project", "analyze", repo.Root, "--json")).Out);
        Assert.Equal("dotnet test \"App.sln\"", json.RootElement.GetProperty("test").GetProperty("value").GetString());
        Assert.Equal("high", json.RootElement.GetProperty("test").GetProperty("confidence").GetString());
        Assert.False(Directory.Exists(Path.Combine(WorkspacePath, "projects")));
        Assert.False(Directory.Exists(Path.Combine(repo.Root, ".autopilot")));

        var missing = await RunAsync("project", "analyze", Path.Combine(_temp.Path, "nope"));
        Assert.Equal(2, missing.Exit);
        Assert.Contains("does not exist", missing.Err);
    }

    private async Task<(int Exit, string Out, string Err)> RunFakeAsync(string repoRoot, string input, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var detection = new Autopilot.Core.Analysis.ProjectDetection(
            new Autopilot.Core.Analysis.ProjectAnalysis
            {
                Folder = repoRoot,
                IsGitRepository = true,
                BaseBranch = new Autopilot.Core.Analysis.Detected("develop", "fake", Autopilot.Core.Analysis.Confidence.High),
                Build = new Autopilot.Core.Analysis.Detected("make build", "fake", Autopilot.Core.Analysis.Confidence.High),
                Test = new Autopilot.Core.Analysis.Detected("make test", "fake", Autopilot.Core.Analysis.Confidence.High),
                TaskSource = new Autopilot.Core.Analysis.Detected("local", "fake", Autopilot.Core.Analysis.Confidence.High),
                Key = new Autopilot.Core.Analysis.Detected("fake", "fake", Autopilot.Core.Analysis.Confidence.High),
                DisplayName = new Autopilot.Core.Analysis.Detected("Fake", "fake", Autopilot.Core.Analysis.Confidence.High),
            },
            new Autopilot.Core.Analysis.ConventionProposal(
                true, null,
                new("develop", 1, []),
                new("task/task-<id>", 0.87, ["task/task-12", "task/task-13"], 0.87),
                new(Autopilot.Core.Analysis.ConventionDetector.CommitIdSubject, 0.9, ["#12 add x"], 0.9),
                new(Autopilot.Core.Analysis.ConventionDetector.CommitConventional, 0.8, ["feat: y"], 0.8),
                new("#<number>", 0.9, []), new("github", 0.9, []), new("make build", 1, []), new("make test", 1, []), new("src/**", 1, []), new(string.Empty, 0, [])));
        var context = new CliContext(new StringReader(input), output, error) { DoctorChecksTools = false, Detector = (_, _) => Task.FromResult(detection) };
        var exit = await CliApp.RunAsync(["project", "add", "fake", "--repo", repoRoot, "--detect", .. args, "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private string SettingsPath => Path.Combine(WorkspacePath, "projects", "fake", "autopilot.json");

    [Fact]
    public async Task Detect_shows_the_proposal_asks_and_writes_the_confirmed_settings()
    {
        using var repo = await TestRepo.CreateAsync();

        var result = await RunFakeAsync(repo.Root, "y\n");

        Assert.Equal(0, result.Exit);
        Assert.Contains("task/task-{id}", result.Out);
        Assert.Contains("87%", result.Out);
        Assert.Contains("task/task-12", result.Out);
        Assert.Contains("#{id} {subject}", result.Out);
        Assert.Contains("{type}: {title}", result.Out);
        Assert.Contains("make build", result.Out);
        Assert.Contains("Add this project?", result.Out);
        var config = ConfigLoader.LoadFile(SettingsPath);
        Assert.Equal("task/task-{id}", config.BranchTemplate);
        Assert.Equal("#{id} {subject}", config.CommitTemplate);
        Assert.Equal("{type}: {title}", config.PrTitleTemplate);
        Assert.Equal("develop", config.BaseBranch);
        Assert.Equal("make test", config.Commands.Test);
    }

    [Theory]
    [InlineData("n\n")]
    [InlineData("\n")]
    [InlineData("")]
    public async Task Detect_without_a_yes_answer_writes_nothing_and_says_so(string answer)
    {
        using var repo = await TestRepo.CreateAsync();

        var result = await RunFakeAsync(repo.Root, answer);

        Assert.Equal(0, result.Exit);
        Assert.Contains("Add this project?", result.Out);
        Assert.Contains("Nothing was added", result.Out);
        Assert.False(Directory.Exists(WorkspacePath));
        Assert.False(File.Exists(SettingsPath));
        Assert.False(Directory.Exists(Path.Combine(WorkspacePath, "projects", "fake")));
    }

    [Fact]
    public async Task Detect_with_yes_does_not_ask()
    {
        using var repo = await TestRepo.CreateAsync();

        var result = await RunFakeAsync(repo.Root, string.Empty, "--yes");

        Assert.Equal(0, result.Exit);
        Assert.DoesNotContain("Add this project?", result.Out);
        Assert.True(File.Exists(SettingsPath));
    }

    [Fact]
    public async Task Set_overrides_values_before_saving()
    {
        using var repo = await TestRepo.CreateAsync();

        var result = await RunFakeAsync(repo.Root, string.Empty, "--yes",
            "--set", "branchTemplate=feat/{id}-{slug}", "--set", "commitTemplate=", "--set", "prTitleTemplate=PR {id}: {title}",
            "--set", "baseBranch=release", "--set", "commands.build=npm run b", "--set", "commands.test=npm t");

        Assert.Equal(0, result.Exit);
        var config = ConfigLoader.LoadFile(SettingsPath);
        Assert.Equal("feat/{id}-{slug}", config.BranchTemplate);
        Assert.Null(config.CommitTemplate);
        Assert.Equal("PR {id}: {title}", config.PrTitleTemplate);
        Assert.Equal("release", config.BaseBranch);
        Assert.Equal("npm run b", config.Commands.Build);
        Assert.Equal("npm t", config.Commands.Test);
    }

    [Theory]
    [InlineData("colour=red")]
    [InlineData("branchTemplate=feature/{slug}")]
    [InlineData("commitTemplate={nope}")]
    [InlineData("baseBranch=two words")]
    [InlineData("noequals")]
    public async Task An_invalid_set_is_a_usage_error_and_writes_nothing(string set)
    {
        using var repo = await TestRepo.CreateAsync();

        var result = await RunFakeAsync(repo.Root, "y\n", "--yes", "--set", set);

        Assert.Equal(2, result.Exit);
        Assert.NotEmpty(result.Err);
        Assert.False(Directory.Exists(Path.Combine(WorkspacePath, "projects", "fake")));
    }

    [Fact]
    public async Task Add_with_detect_uses_the_detected_values_and_says_why()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["App.sln"] = "", ["src/App/App.csproj"] = "<Project/>", ["CLAUDE.md"] = "rules" });
        await Autopilot.Core.Process.ProcessRunner.RunAsync("git", ["remote", "add", "origin", "https://dev.azure.com/contoso/Shop/_git/shop-api"], repo.Root);

        var add = await RunAsync("project", "add", "shop", "--repo", repo.Root, "--detect", "--yes");

        Assert.Equal(0, add.Exit);
        Assert.Contains("What was detected, and why", add.Out);
        Assert.Contains("Solution file App.sln", add.Out);
        var config = ConfigLoader.Load(repo.Root, Path.Combine(WorkspacePath, "projects", "shop"));
        Assert.Equal("dotnet build \"App.sln\"", config.Commands.Build);
        Assert.Contains("src/**", config.WritablePaths);
        Assert.Empty(config.Context); // found rules documents are listed, not selected: a person adds them
        Assert.Contains("CLAUDE.md", add.Out);
        Assert.Equal("azure-devops", config.Modules.WorkItems.Type);
        Assert.Equal("contoso", config.Modules.WorkItems.Settings["organizationUrl"].Split('/')[^1]);
        Assert.Equal("Shop", config.Modules.WorkItems.Settings["project"]);
        using var show = JsonDocument.Parse((await RunAsync("project", "show", "shop", "--json")).Out);
        Assert.Equal("azure-devops", show.RootElement.GetProperty("taskSource").GetString());

        // An explicit --source and --base-branch win over what was detected.
        var local = await RunAsync("project", "add", "shop-local", "--repo", repo.Root, "--detect", "--yes", "--source", "local", "--base-branch", "trunk");
        Assert.Equal(0, local.Exit);
        var localConfig = ConfigLoader.Load(repo.Root, Path.Combine(WorkspacePath, "projects", "shop-local"));
        Assert.Equal("local", localConfig.Modules.WorkItems.Type);
        Assert.Equal("trunk", localConfig.BaseBranch);
    }
}
