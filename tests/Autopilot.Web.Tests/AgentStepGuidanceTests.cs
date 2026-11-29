using System.Net;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;

namespace Autopilot.Web.Tests;

/// <summary>#340: the Agent step shows the effective model per role and warns when the gate limits look tight for the history.</summary>
public sealed class AgentStepGuidanceTests
{
    private static JsonElement Role(JsonElement models, string role) =>
        models.EnumerateArray().Single(m => m.GetProperty("role").GetString() == role);

    [Fact]
    public async Task The_effective_model_is_the_default_when_the_model_field_is_empty()
    {
        await using var ui = new UiFixture();
        var (status, models) = await ui.PostAsync("/api/wizard/models", ui.Draft());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["triage", "implementer", "reviewer"], models.EnumerateArray().Select(m => m.GetProperty("role").GetString()!).ToArray());
        foreach (var m in models.EnumerateArray())
        {
            Assert.Equal("default", m.GetProperty("source").GetString());
            Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("model").GetString()));
            Assert.Empty(m.GetProperty("problems").EnumerateArray());
        }
    }

    [Fact]
    public async Task The_effective_model_comes_from_the_project_when_the_field_is_set()
    {
        await using var ui = new UiFixture();
        var draft = new { key = "demo", repositoryFolder = ui.RepoFolder, baseBranch = "main", implementer = new { model = "opus", maxToolCalls = 60 } };

        var (_, models) = await ui.PostAsync("/api/wizard/models", draft);

        var implementer = Role(models, "implementer");
        Assert.Equal("opus", implementer.GetProperty("model").GetString());
        Assert.Equal("project", implementer.GetProperty("source").GetString());
        Assert.Equal("default", Role(models, "reviewer").GetProperty("source").GetString());
    }

    [Fact]
    public async Task An_unknown_model_shows_the_resolver_problem_instead_of_a_silent_fallback()
    {
        await using var ui = new UiFixture();
        var draft = new { key = "demo", repositoryFolder = ui.RepoFolder, baseBranch = "main", reviewer = new { model = "gpt-9", maxToolCalls = 30 } };

        var (_, models) = await ui.PostAsync("/api/wizard/models", draft);

        var reviewer = Role(models, "reviewer");
        Assert.Equal("default", reviewer.GetProperty("source").GetString());
        var problem = Assert.Single(reviewer.GetProperty("problems").EnumerateArray()).GetString()!;
        Assert.Contains("\"gpt-9\"", problem, StringComparison.Ordinal);
        Assert.Contains("unknown", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_settings_page_reads_the_effective_models_of_a_registered_project()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var draft = new { key = "demo", repositoryFolder = ui.RepoFolder, baseBranch = "main", triage = new { model = "haiku", maxToolCalls = 20 } };

        var (status, models) = await ui.PostAsync("/api/projects/demo/setup/models", draft);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("haiku", Role(models, "triage").GetProperty("model").GetString());
        Assert.Equal("project", Role(models, "triage").GetProperty("source").GetString());
    }

    [Fact]
    public void A_history_above_the_files_limit_gives_a_warning_that_names_the_percentile_the_limit_and_a_suggestion()
    {
        var changes = Enumerable.Range(0, 10).Select(i => new ChangeSize(9, 40)).ToList();

        var line = Assert.Single(SetupService.GateHistoryLines(changes, new GateConfig(), "main"));

        Assert.Equal(CheckLine.Warn, line.Status);
        Assert.Equal("gate limits", line.Name);
        Assert.Contains("up to 9 files changed (90th percentile)", line.Detail, StringComparison.Ordinal);
        Assert.Contains("gate.maxFilesChanged is 6", line.Detail, StringComparison.Ordinal);
        Assert.Contains("needs-human", line.Detail, StringComparison.Ordinal);
        Assert.Contains("History suggests gate.maxFilesChanged = 9", line.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public void A_history_within_the_limits_gives_no_warning()
    {
        var changes = Enumerable.Range(0, 10).Select(i => new ChangeSize(3, 40)).ToList();

        var lines = SetupService.GateHistoryLines(changes, new GateConfig(), "main");

        Assert.DoesNotContain(lines, l => l.Status is CheckLine.Warn or CheckLine.Fail);
        Assert.Equal(CheckLine.Ok, Assert.Single(lines).Status);
    }

    [Fact]
    public void A_history_that_is_too_short_gives_no_warning()
    {
        var changes = Enumerable.Range(0, 4).Select(i => new ChangeSize(50, 900)).ToList();

        var line = Assert.Single(SetupService.GateHistoryLines(changes, new GateConfig(), "main"));

        Assert.Equal(CheckLine.Skip, line.Status);
        Assert.Contains("Only 4 merged changes", line.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Step_5_warns_about_a_tight_limit_from_the_repository_history_and_still_passes()
    {
        await using var ui = new UiFixture();
        var repo = Path.Combine(Path.GetTempPath(), "autopilot-history-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "config", "user.email", "t@example.com");
        await GitAsync(repo, "config", "user.name", "Test");
        await GitAsync(repo, "config", "commit.gpgsign", "false");
        for (var n = 0; n < 6; n++)
        {
            // A component, its template, its style and two translation files, plus two more: 7 files each.
            foreach (var file in new[] { "button.ts", "button.html", "button.css", "en.json", "de.json", "index.ts", "routes.ts" })
            {
                var path = Path.Combine(repo, "src", file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, $"line {n}\n");
            }

            await GitAsync(repo, "add", "-A");
            await GitAsync(repo, "commit", "-q", "-m", $"change {n}");
        }

        var draft = new { key = "web", repositoryFolder = repo, baseBranch = "main", buildCommand = "make", testCommand = "make test", writablePaths = new[] { "src/**" } };
        var (status, result) = await ui.PostAsync("/api/wizard/check", new { step = 5, draft });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.GetProperty("passed").GetBoolean(), result.ToString());
        var gate = Assert.Single(result.GetProperty("checks").EnumerateArray(), c => c.GetProperty("name").GetString() == "gate limits");
        Assert.Equal("warn", gate.GetProperty("status").GetString());
        Assert.Contains("up to 7 files changed", gate.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Contains("gate.maxFilesChanged = 7", gate.GetProperty("fix").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_help_text_says_a_change_over_a_limit_goes_to_a_person_and_explains_the_test_change_rule()
    {
        var form = File.ReadAllText(Wwwroot("js/setupform.js"));

        Assert.Contains("goes to a person (needs-human)", form, StringComparison.Ordinal);
        Assert.Contains("only edits a stylesheet (button.css) or only a template (button.html) touches no test file, so it is blocked", form, StringComparison.Ordinal);
        Assert.Contains("TEST_CHANGE_HELP))", form, StringComparison.Ordinal);
        Assert.Contains("loadEffectiveModels(draft, ctx.projectKey)", form, StringComparison.Ordinal);
        Assert.Contains("m.problems", form, StringComparison.Ordinal);
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        var r = await GitClient.RunAsync(dir, args);
        Assert.True(r.Succeeded, $"git {string.Join(' ', args)}: {r.StandardError}");
    }

    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
    }
}
