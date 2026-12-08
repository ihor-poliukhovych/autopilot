using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Import from the Claude app (task 585, slice 4): the cron mapping, SKILL.md front matter, the default ticks and importing twice.</summary>
public sealed class ClaudeAppImportTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public ClaudeAppImportTests()
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Tasks);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Repo => Path.Combine(_temp, "repo");

    private string Tasks => Path.Combine(_temp, "scheduled-tasks");

    private PromptScheduleStore Store() => new(new Ws(Path.Combine(_temp, "ws")), "demo");

    private ClaudeAppImporter Importer() => new(Tasks, Repo);

    private void Skill(string id, string text)
    {
        Directory.CreateDirectory(Path.Combine(Tasks, id));
        File.WriteAllText(Path.Combine(Tasks, id, "SKILL.md"), text);
    }

    private void Automations(params (string Id, string Title, string? Cron, bool Enabled)[] tasks)
    {
        var folder = Path.Combine(Repo, ".claude", "autopilot-runs");
        Directory.CreateDirectory(folder);
        var items = tasks.Select(t => $$"""{"taskId":"{{t.Id}}","title":"{{t.Title}}","cronExpression":{{(t.Cron is null ? "null" : "\"" + t.Cron + "\"")}},"enabled":{{(t.Enabled ? "true" : "false")}}}""");
        File.WriteAllText(Path.Combine(folder, "automations.json"), $$"""{"tasks":[{{string.Join(',', items)}}]}""");
    }

    [Theory]
    [InlineData("4 9 * * *", "daily", "09:04")]
    [InlineData("0 3 * * *", "daily", "03:00")]
    [InlineData("4 9 * * 1-5", "weekdays", "09:04")]
    [InlineData("0 8 * * 1", "mon", "08:00")]
    [InlineData("0 8 * * 1,3", "mon,wed", "08:00")]
    [InlineData("0 6 * * 6", "sat", "06:00")]
    [InlineData("0 6 * * 0", "sun", "06:00")]
    [InlineData("0 6 * * 7", "sun", "06:00")]
    [InlineData("30 8 * * 1,2,3,4,5", "weekdays", "08:30")]
    public void The_cron_forms_that_map_give_a_repeat_and_a_time(string cron, string repeat, string at)
    {
        var result = CronMapping.Map(cron);

        Assert.True(result.Ok);
        Assert.Equal(repeat, result.Repeat);
        Assert.Equal(at, result.At);
    }

    [Theory]
    [InlineData("*/30 * * * *", "fixed time")]
    [InlineData("0 9-17 * * 1-5", "fixed time")]
    [InlineData("0 */2 * * *", "fixed time")]
    [InlineData("0 9 15 12 *", "date or month")]
    [InlineData("0 9 1 * *", "date or month")]
    [InlineData("0 9 * * 1-3", "list of single days")]
    [InlineData("0 9 * * mon", "list of single days")]
    [InlineData("0 9 * *", "4 fields")]
    [InlineData("", "no cron")]
    [InlineData(null, "no cron")]
    [InlineData("0 24 * * *", "fixed time")]
    public void Any_other_cron_is_refused_with_a_reason(string? cron, string reasonPart)
    {
        var result = CronMapping.Map(cron);

        Assert.False(result.Ok);
        Assert.Contains(reasonPart, result.Reason);
    }

    [Fact]
    public void Front_matter_gives_name_and_description_and_the_body_is_the_prompt_unchanged()
    {
        var skill = SkillFile.Parse("---\r\nname: daily-standup-status\r\ndescription: \"Status of the day\"\r\n---\r\n\r\nLine one.\r\n  Line two: keep.\r\n");

        Assert.Equal("daily-standup-status", skill.Name);
        Assert.Equal("Status of the day", skill.Description);
        Assert.Equal("Line one.\r\n  Line two: keep.\r\n", skill.Prompt);
    }

    [Fact]
    public void A_file_without_front_matter_is_all_prompt()
    {
        var skill = SkillFile.Parse("Just do it.\n---\nnot front matter");

        Assert.Null(skill.Name);
        Assert.Equal("Just do it.\n---\nnot front matter", skill.Prompt);
        Assert.Null(SkillFile.Parse("---\nname: x\nno closing line").Name);
    }

    [Fact]
    public void Write_folders_are_the_folders_outside_the_repository_that_the_prompt_names()
    {
        var folders = ClaudeAppImporter.WriteFolders(
            @"Write the report to D:\Reports\Daily\status.md and read C:\Repo\src\a.cs. Also E:\Share\Out\ and ""F:\Notes\"". Not C:\ alone, not D:\Reports\Daily\old.",
            @"C:\Repo");

        Assert.Equal([@"D:\Reports\Daily", @"E:\Share\Out", @"F:\Notes"], folders);
    }

    private void Seed()
    {
        Automations(
            ("daily-standup-status", "Daily standup status", "4 9 * * 1-5", true),
            ("goops-nightly-docs", "Nightly docs", "0 3 * * *", true),
            ("automations-export", "Automations export", "0 1 * * *", true),
            ("staffapp-chat-signal", "StaffApp chat", "0 8 * * 1", true),
            ("every-half-hour", "Often", "*/30 * * * *", true),
            ("off-in-app", "Off", "0 8 * * *", false),
            ("no-skill", "No skill", "0 8 * * *", true));
        Skill("daily-standup-status", "---\nname: daily-standup-status\ndescription: d\n---\nWrite the status.");
        Skill("goops-nightly-docs", "---\nname: goops-nightly-docs\n---\nClean the docs.");
        Skill("automations-export", "---\nname: automations-export\n---\nExport.");
        Skill("staffapp-chat-signal", "---\nname: staffapp-chat-signal\n---\nRead the chat.");
        Skill("every-half-hour", "---\nname: every-half-hour\n---\nOften.");
        Skill("off-in-app", "---\nname: off-in-app\n---\nOff.");
        Skill("not-in-json", "---\nname: not-in-json\n---\nMissing from automations.json.");
    }

    [Fact]
    public void Only_enabled_tasks_of_automations_json_are_offered_and_all_but_the_export_are_ticked()
    {
        Seed();

        var candidates = Importer().Candidates(Store());

        Assert.Equal(
            ["automations-export", "daily-standup-status", "every-half-hour", "goops-nightly-docs", "no-skill", "staffapp-chat-signal"],
            candidates.Select(c => c.TaskId).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(
            ["daily-standup-status", "goops-nightly-docs", "staffapp-chat-signal"],
            candidates.Where(c => c.Ticked).Select(c => c.TaskId).Order(StringComparer.Ordinal).ToArray());
        Assert.False(candidates.Single(c => c.TaskId == "automations-export").Ticked);
        Assert.True(candidates.Single(c => c.TaskId == "automations-export").Importable);
        Assert.Contains("fixed time", candidates.Single(c => c.TaskId == "every-half-hour").CannotImport);
        Assert.Contains("SKILL.md", candidates.Single(c => c.TaskId == "no-skill").CannotImport);
        Assert.Equal("weekdays 09:04", candidates.Single(c => c.TaskId == "daily-standup-status").When);
        Assert.Equal("mon 08:00", candidates.Single(c => c.TaskId == "staffapp-chat-signal").When);
    }

    [Fact]
    public void Import_creates_the_ticked_ones_off_with_the_prompt_unchanged_and_a_dry_run_creates_nothing()
    {
        Seed();
        var store = Store();

        var would = Importer().Import(store, null, dryRun: true);
        Assert.Equal(3, would.Count);
        Assert.Empty(store.List());

        var created = Importer().Import(store, null, dryRun: false);

        Assert.Equal(3, created.Count);
        var standup = store.Get("daily-standup-status")!;
        Assert.False(standup.Enabled);
        Assert.Equal("daily-standup-status", standup.ImportedFrom);
        Assert.Equal("Daily standup status", standup.Name);
        Assert.Equal("Write the status.", standup.Prompt);
        Assert.Equal("weekdays", standup.Repeat);
        Assert.Equal("09:04", standup.At);
        Assert.Empty(standup.McpServers);
        Assert.Null(store.Get("automations-export"));
        Assert.DoesNotContain(store.List(), s => s.Enabled);
    }

    [Fact]
    public void Importing_twice_creates_nothing_new_and_the_pending_list_empties()
    {
        Seed();
        var store = Store();
        Assert.Equal(4, Importer().Pending(store).Count);

        Importer().Import(store, null, false);
        var second = Importer().Import(store, null, false);

        Assert.Empty(second);
        Assert.Equal(3, store.List().Count);
        Assert.Equal(["automations-export"], Importer().Pending(store).Select(c => c.TaskId).ToArray());

        // The export can still be picked by hand, once.
        Assert.Single(Importer().Import(store, ["automations-export"], false));
        Assert.Empty(Importer().Import(store, ["automations-export"], false));
    }

    [Fact]
    public void A_task_is_still_on_while_automations_json_says_enabled()
    {
        Seed();

        Assert.True(Importer().StillOn("daily-standup-status"));
        Assert.False(Importer().StillOn("off-in-app"));
        Assert.False(Importer().StillOn("unknown"));
        Assert.Equal("The Claude app task x is still on; turn it off there first or it runs twice.", ClaudeAppImporter.WarningFor("x"));
    }

    [Fact]
    public void Without_automations_json_nothing_is_offered()
    {
        Skill("lonely", "---\nname: lonely\n---\nHi.");

        Assert.Empty(Importer().Candidates(Store()));
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    private string Export(string json)
    {
        var folder = Path.Combine(Repo, ".claude", "autopilot-runs");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "automations.json");
        File.WriteAllText(file, json);
        return file;
    }

    [Fact]
    public void The_mirror_reads_schedule_runs_summary_and_export_time_of_a_made_up_export()
    {
        Export("""
            {"exportedAt":"2026-12-03T10:00:00Z","tasks":[
              {"taskId":"alpha-report","title":"Alpha report","schedule":"At 07:00 AM, Monday through Friday","cronExpression":"0 7 * * 1-5","enabled":true,
               "nextRunAt":"2026-12-04T07:00:00Z","lastRunAt":"2026-12-03T07:00:03Z","totalRuns":12,
               "runs":[
                 {"status":"succeeded","startedAt":"2026-12-02T07:00:00Z","summary":"Older summary.","error":null},
                 {"status":"failed","startedAt":"2026-12-03T07:00:00Z","summary":null,"error":"boom"}]},
              {"taskId":"beta-check","title":"Beta check","cronExpression":"0 8 * * *","enabled":false,"nextRunAt":null}]}
            """);

        var mirror = Importer().Mirror(Store(), Now);

        Assert.Equal(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero), mirror.ExportedAt);
        Assert.False(mirror.ExportedAtFromFile);
        Assert.False(mirror.Stale);
        var alpha = mirror.Tasks[0];
        Assert.Equal("At 07:00 AM, Monday through Friday", alpha.Schedule);
        Assert.Equal(12, alpha.TotalRuns);
        Assert.Equal(["failed", "succeeded"], alpha.Runs.Select(r => r.Status!).ToArray());
        Assert.True(alpha.Runs[0].NeedsLook);
        Assert.False(alpha.Runs[1].NeedsLook);
        Assert.Equal("Older summary.", alpha.LastSummary);
        var beta = mirror.Tasks[1];
        Assert.False(beta.Enabled);
        Assert.Null(beta.NextRunAt);
        Assert.Null(beta.Schedule);
        Assert.Empty(beta.Runs);
        Assert.Null(beta.LastSummary);
        Assert.Null(beta.TotalRuns);
    }

    [Fact]
    public void The_mirror_keeps_only_the_last_ten_runs_and_takes_alternative_field_names()
    {
        var runs = string.Join(',', Enumerable.Range(1, 12).Select(i => $$"""{"state":"succeeded","started":"2026-11-{{i:D2}}T07:00:00Z","result":"run {{i}}"}"""));
        Export($$"""{"generated_at":1764756000,"tasks":[{"taskId":"gamma","title":"Gamma","recentRuns":[{{runs}}]}]}""");

        var mirror = Importer().Mirror(Store(), Now);

        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1764756000), mirror.ExportedAt);
        var task = Assert.Single(mirror.Tasks);
        Assert.Equal(10, task.Runs.Count);
        Assert.Equal("run 12", task.LastSummary);
        Assert.Equal(new DateTimeOffset(2026, 11, 12, 7, 0, 0, TimeSpan.Zero), task.LastRunAt);
    }

    [Fact]
    public void An_unknown_run_status_needs_a_look_and_running_does_not()
    {
        Assert.True(new MirrorRun("cancelled", null, null, null).NeedsLook);
        Assert.True(new MirrorRun("succeeded", null, null, "x").NeedsLook);
        Assert.False(new MirrorRun("running", null, null, null).NeedsLook);
        Assert.False(new MirrorRun(null, null, null, null).NeedsLook);
    }

    [Fact]
    public void An_export_older_than_two_days_is_stale_and_without_exportedAt_the_file_time_stands_in()
    {
        Export("""{"exportedAt":"2026-12-01T11:00:00Z","tasks":[{"taskId":"a","title":"A"}]}""");
        Assert.True(Importer().Mirror(Store(), Now).Stale);

        var file = Export("""{"tasks":[{"taskId":"a","title":"A"}]}""");
        File.SetLastWriteTimeUtc(file, Now.UtcDateTime.AddDays(-3));
        var old = Importer().Mirror(Store(), Now);
        Assert.True(old.ExportedAtFromFile);
        Assert.True(old.Stale);

        File.SetLastWriteTimeUtc(file, Now.UtcDateTime.AddHours(-1));
        Assert.False(Importer().Mirror(Store(), Now).Stale);
    }

    [Fact]
    public void An_imported_task_is_not_in_the_mirror_and_opening_it_writes_nothing()
    {
        Skill("alpha", "---\nname: alpha\n---\nDo it.");
        var file = Export("""{"exportedAt":"2026-12-03T10:00:00Z","tasks":[{"taskId":"alpha","title":"Alpha","cronExpression":"0 7 * * *","enabled":true},{"taskId":"delta","title":"Delta","enabled":true}]}""");
        var store = Store();
        Importer().Import(store, ["alpha"], false);
        var before = File.ReadAllBytes(file);
        var stamp = File.GetLastWriteTimeUtc(file);

        var mirror = Importer().Mirror(store, Now);

        Assert.Equal(["delta"], mirror.Tasks.Select(t => t.TaskId).ToArray());
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
    }

    [Fact]
    public void A_missing_or_broken_export_gives_an_empty_mirror()
    {
        Assert.Empty(Importer().Mirror(Store(), Now).Tasks);
        Export("not json");
        Assert.Empty(Importer().Mirror(Store(), Now).Tasks);
        Export("[1,2]");
        Assert.Empty(Importer().Mirror(Store(), Now).Tasks);
    }
}
