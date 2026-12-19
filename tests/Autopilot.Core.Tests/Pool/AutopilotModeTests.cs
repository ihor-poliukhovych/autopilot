using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class AutopilotModeTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true };

    public AutopilotModeTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> RunAsync(string id, ImplementOutcome afterAnswer = ImplementOutcome.Published)
    {
        _pool.Add(id);
        var asked = false;
        var runner = new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (task, _) =>
            {
                var first = !asked;
                asked = true;
                return Task.FromResult(first ? new ImplementResult(task, ImplementOutcome.NotReady, "needs-human", "autopilot/" + task) : new ImplementResult(task, afterAnswer, "ok", "autopilot/" + task));
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            });
        return runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
    }

    private void Ask(string id, string? topic)
    {
        _tasks.Infos[id] = new PoolTaskInfo("Task " + id, "Body", ["src/" + id + "/**"], [], Topic: topic);
        _tasks.Questions[id] = "Which one?";
    }

    private static MasterAnswer Answer(string category) => new(true, 1, "Option one.", "Easy to undo.", category, true);

    // ---------- settings ----------

    [Fact]
    public void Autopilot_mode_is_off_by_default_and_secrets_and_paid_stay_human()
    {
        var master = new AutopilotConfig().Pool.Master;
        Assert.False(master.AnswerHumanQuestions);
        Assert.Equal(["secrets", "stored-data", "contracts", "paid", "settings", "rules"], master.StayHuman);
    }

    [Fact]
    public void A_config_file_without_the_new_settings_loads_with_the_defaults()
    {
        var config = ConfigLoader.Parse("""{ "pool": { "master": { "model": "sonnet", "maxDecisionsPerRun": 3 } } }""");
        Assert.False(config.Pool.Master.AnswerHumanQuestions);
        Assert.Equal(["secrets", "stored-data", "contracts", "paid", "settings", "rules"], config.Pool.Master.StayHuman);
        Assert.Equal("sonnet", config.Pool.Master.Model);
    }

    [Fact]
    public void The_settings_survive_a_save_and_load_and_an_unknown_category_is_rejected()
    {
        var config = new AutopilotConfig { Pool = new PoolConfig { Master = new PoolMasterConfig { AnswerHumanQuestions = true, StayHuman = ["secrets", "contracts"] } } };
        var loaded = ConfigLoader.Parse(ConfigLoader.Serialize(config));
        Assert.True(loaded.Pool.Master.AnswerHumanQuestions);
        Assert.Equal(["secrets", "contracts"], loaded.Pool.Master.StayHuman);

        var folder = Path.Combine(_temp, "project");
        Directory.CreateDirectory(folder);
        ConfigLoader.Save(config, folder);
        var fromDisk = ConfigLoader.Load(folder);
        Assert.True(fromDisk.Pool.Master.AnswerHumanQuestions);
        Assert.Equal(["secrets", "contracts"], fromDisk.Pool.Master.StayHuman);

        var bad = config with { Pool = config.Pool with { Master = config.Pool.Master with { StayHuman = ["secrets", "gossip"] } } };
        Assert.Contains(ConfigLoader.Validate(bad), p => p.Contains("pool.master.stayHuman", StringComparison.Ordinal) && p.Contains("gossip", StringComparison.Ordinal));
    }

    [Fact]
    public void The_workspace_switch_wins_and_the_old_project_key_counts_only_until_it_is_set()
    {
        var project = new PoolConfig { Master = new PoolMasterConfig { AnswerHumanQuestions = true, StayHuman = ["secrets"] } };

        var none = PoolSettingsResolver.Resolve(project, null);
        Assert.True(none.AnswerHumanQuestions!.Value);
        Assert.Equal(PoolSettingSources.Project, none.AnswerHumanQuestions.Source);
        Assert.Equal(["secrets"], none.StayHuman!.Value);

        var off = PoolSettingsResolver.Resolve(project, new PoolOverride(null, null, null, null, null, ["paid", "rules"]), workspaceAutopilotMode: false);
        Assert.False(off.AnswerHumanQuestions!.Value);
        Assert.Equal(PoolSettingSources.Workspace, off.AnswerHumanQuestions.Source);
        Assert.Equal(["paid", "rules"], off.StayHuman!.Value);
        Assert.Equal(PoolSettingSources.Pool, off.StayHuman.Source);

        var on = PoolSettingsResolver.Resolve(new PoolConfig(), null, workspaceAutopilotMode: true);
        Assert.True(on.AnswerHumanQuestions!.Value);
        Assert.Equal(PoolSettingSources.Workspace, on.AnswerHumanQuestions.Source);

        // The switch is stored in the workspace and read back by the pool state.
        Assert.Null(_state.AutopilotMode());
        new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(true);
        Assert.True(_state.AutopilotMode());
        _state.SetOverride(new PoolOverride(null, null, null, null, null, ["paid"]));
        Assert.Equal(["paid"], _state.Override()!.StayHuman);
    }

    [Fact]
    public void The_old_project_key_moves_to_the_workspace_switch_and_leaves_the_file()
    {
        var file = Path.Combine(_temp, "move", "autopilot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "pool": { "concurrency": 2, "master": { "enabled": true, "answerHumanQuestions": true } } }""");
        var settings = new Autopilot.Core.Workspace.WorkspaceSettings(_workspace);

        Assert.True(Autopilot.Core.Settings.AutopilotModeMigration.MoveToWorkspace(settings, file));

        Assert.True(settings.AutopilotModeValue());
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("answerHumanQuestions", text, StringComparison.Ordinal);
        Assert.Equal(2, ConfigLoader.Parse(text).Pool.Concurrency);
        Assert.True(ConfigLoader.Parse(text).Pool.Master.Enabled);

        // Nothing left to move: the file stays as it is.
        Assert.Null(Autopilot.Core.Settings.AutopilotModeMigration.MoveToWorkspace(settings, file));
        Assert.Equal(text, File.ReadAllText(file));
    }

    [Fact]
    public void A_switch_already_set_is_kept_when_an_old_key_is_found()
    {
        var file = Path.Combine(_temp, "kept", "autopilot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{ "pool": { "master": { "answerHumanQuestions": true } } }""");
        var settings = new Autopilot.Core.Workspace.WorkspaceSettings(_workspace);
        settings.SetAutopilotMode(false);

        Assert.True(Autopilot.Core.Settings.AutopilotModeMigration.MoveToWorkspace(settings, file));

        Assert.False(settings.AutopilotModeValue());
        Assert.DoesNotContain("answerHumanQuestions", File.ReadAllText(file), StringComparison.Ordinal);
    }

    [Fact]
    public void The_migration_only_adds_nullable_columns_and_old_rows_still_load()
    {
        _state.AddDecision("1", DecisionKinds.Answer, "q", "a", "r", "other", _clock.GetUtcNow());
        Assert.False(Assert.Single(_state.Decisions()).SelfAnsweredForHuman);

        using var connection = _workspace.Open();
        foreach (var (table, column) in new[] { ("pool_overrides", "answer_human_questions"), ("pool_overrides", "stay_human"), ("pool_decisions", "self_answered_for_human") })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT \"notnull\" FROM pragma_table_info('{table}') WHERE name = '{column}'";
            Assert.Equal(0L, command.ExecuteScalar());
        }
    }

    // ---------- the master ----------

    [Fact]
    public async Task With_the_mode_off_an_always_ask_question_is_parked_as_before()
    {
        Ask("1", PoolCategories.StoredData);
        _master.Answer = _ => Answer(PoolCategories.Other);

        var result = await RunAsync("1", ImplementOutcome.NotReady);

        Assert.Empty(_master.Asked);
        Assert.Empty(result.Decisions);
        Assert.Equal(PoolCategories.StoredData, Assert.Single(_state.Parked()).Category);
    }

    [Fact]
    public async Task With_default_settings_a_stored_data_question_stays_with_a_person_and_the_park_names_the_category()
    {
        // The list is written out: in Autopilot mode an unset list is secrets and paid (ADR 0214).
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true, StayHuman = [.. PoolCategories.All] } };
        Ask("1", PoolCategories.StoredData);
        _master.Answer = _ => Answer(PoolCategories.Other);

        var result = await RunAsync("1", ImplementOutcome.NotReady);

        Assert.Empty(result.Decisions);
        Assert.Empty(_state.Decisions());
        Assert.Equal(PoolCategories.StoredData, Assert.Single(_state.Parked()).Category);
    }

    [Fact]
    public async Task With_no_project_stayHuman_in_Autopilot_mode_a_rules_question_is_answered_by_the_master()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        Ask("1", PoolCategories.Rules);
        _master.Answer = _ => Answer(PoolCategories.Other);

        var result = await RunAsync("1");

        Assert.Single(result.Done);
        Assert.Empty(_state.Parked());
        Assert.True(Assert.Single(_state.Decisions()).SelfAnsweredForHuman);
    }

    [Fact]
    public async Task With_no_project_stayHuman_in_Autopilot_mode_a_secrets_question_stays_with_a_person()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        Ask("1", PoolCategories.Secrets);
        _master.Answer = _ => Answer(PoolCategories.Other);

        var result = await RunAsync("1", ImplementOutcome.NotReady);

        Assert.Empty(result.Decisions);
        Assert.Equal(PoolCategories.Secrets, Assert.Single(_state.Parked()).Category);
    }

    [Fact]
    public async Task With_stored_data_removed_from_stayHuman_the_master_answers_an_always_ask_category_and_the_decision_carries_the_flag()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true, StayHuman = ["secrets", "contracts", "paid", "settings", "rules"] } };
        Ask("1", PoolCategories.StoredData);
        _master.Answer = _ => Answer(PoolCategories.Other);

        var result = await RunAsync("1");

        Assert.Single(result.Done);
        Assert.Empty(_state.Parked());
        var decision = Assert.Single(_state.Decisions());
        Assert.True(decision.SelfAnsweredForHuman);
        Assert.Equal(PoolCategories.StoredData, decision.Category);
        Assert.Equal("Easy to undo.", decision.Reason);
        Assert.Equal(DecisionKinds.Answer, decision.Kind);
    }

    [Fact]
    public async Task With_the_mode_on_the_category_the_master_names_is_also_recorded()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true, StayHuman = ["secrets", "paid"] } };
        Ask("1", null);
        _master.Answer = _ => Answer(PoolCategories.Settings);

        await RunAsync("1");

        var decision = Assert.Single(_state.Decisions());
        Assert.True(decision.SelfAnsweredForHuman);
        Assert.Equal(PoolCategories.Settings, decision.Category);
    }

    [Fact]
    public async Task A_question_outside_the_always_ask_list_is_not_flagged()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        Ask("1", null);
        _master.Answer = _ => Answer(PoolCategories.Other);

        await RunAsync("1");

        Assert.False(Assert.Single(_state.Decisions()).SelfAnsweredForHuman);
    }

    [Theory]
    [InlineData("secrets")]
    [InlineData("paid")]
    public async Task With_the_mode_on_secrets_and_paid_still_go_to_a_person_by_topic(string topic)
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        Ask("1", topic);
        _master.Answer = _ => Answer(PoolCategories.Other);

        await RunAsync("1", ImplementOutcome.NotReady);

        Assert.Empty(_master.Asked);
        Assert.Empty(_state.Decisions());
        Assert.Equal(topic, Assert.Single(_state.Parked()).Category);
    }

    [Theory]
    [InlineData("secrets")]
    [InlineData("paid")]
    public async Task With_the_mode_on_secrets_and_paid_still_go_to_a_person_when_the_master_names_them(string category)
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        Ask("1", null);
        _master.Answer = _ => Answer(category);

        await RunAsync("1", ImplementOutcome.NotReady);

        Assert.Empty(_tasks.Answers);
        Assert.Empty(_state.Decisions());
        Assert.Equal(category, Assert.Single(_state.Parked()).Category);
    }

    [Fact]
    public async Task A_category_removed_from_stayHuman_can_be_answered_and_the_workspace_switch_turns_the_mode_on()
    {
        new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(true);
        _state.SetOverride(new PoolOverride(null, null, null, null, null, ["secrets"]));
        Ask("1", PoolCategories.Paid);
        _master.Answer = _ => Answer(PoolCategories.Other);

        await RunAsync("1");

        var decision = Assert.Single(_state.Decisions());
        Assert.True(decision.SelfAnsweredForHuman);
        Assert.Equal(PoolCategories.Paid, decision.Category);
    }

    [Fact]
    public async Task The_workspace_switch_off_wins_over_the_old_project_key()
    {
        _config = _config with { Master = new PoolMasterConfig { AnswerHumanQuestions = true } };
        new Autopilot.Core.Workspace.WorkspaceSettings(_workspace).SetAutopilotMode(false);
        Ask("1", PoolCategories.StoredData);
        _master.Answer = _ => Answer(PoolCategories.Other);

        await RunAsync("1", ImplementOutcome.NotReady);

        Assert.Empty(_master.Asked);
        Assert.Single(_state.Parked());
    }
}
