using System.Net;
using System.Text.Json.Nodes;
using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;

namespace Autopilot.Web.Tests;

/// <summary>The one Pipeline choice of the project settings, the setup form and the Pool header (task 459).</summary>
public sealed class PipelineChoiceTests
{
    private static string Wwwroot(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir.FullName, "src", "Autopilot.Web", "wwwroot", .. parts]));
    }

    private static async Task<JsonObject> LoadDraftAsync(UiFixture ui)
    {
        var (_, current) = await ui.GetAsync("/api/projects/demo/setup");
        return JsonNode.Parse(current.GetRawText())!.AsObject();
    }

    // ----- the list endpoint -----

    [Fact]
    public async Task The_list_returns_every_registered_pipeline_with_ordered_steps_and_marks_the_default()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (status, body) = await ui.GetAsync("/api/projects/demo/pipelines");

        Assert.Equal(HttpStatusCode.OK, status);
        var list = body.GetProperty("pipelines").EnumerateArray().ToList();
        Assert.Equal(PipelineRegistry.All.Select(d => d.Id), list.Select(p => p.GetProperty("id").GetString()));
        foreach (var (item, def) in list.Zip(PipelineRegistry.All))
        {
            Assert.Equal(def.Name, item.GetProperty("name").GetString());
            Assert.Equal(def.Description, item.GetProperty("description").GetString());
            Assert.Equal(def.Steps.Select(s => s.Name), item.GetProperty("steps").EnumerateArray().Select(s => s.GetString()));
            Assert.Equal(def.Id == PipelineRegistry.DefaultId, item.GetProperty("current").GetBoolean());
        }

        Assert.Equal(PipelineRegistry.DefaultId, body.GetProperty("current").GetString());
        Assert.Equal(PipelineRegistry.Get(PipelineRegistry.DefaultId).Name, body.GetProperty("currentName").GetString());
    }

    [Fact]
    public async Task The_list_marks_the_full_pipeline_as_not_selectable_with_the_reason()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (_, body) = await ui.GetAsync("/api/projects/demo/pipelines");

        var list = body.GetProperty("pipelines").EnumerateArray().ToDictionary(p => p.GetProperty("id").GetString()!);
        Assert.True(list["simple"].GetProperty("selectable").GetBoolean());
        Assert.False(list["full"].GetProperty("selectable").GetBoolean());
        Assert.Contains("cannot run yet", list["full"].GetProperty("notSelectableReason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_list_without_a_project_marks_the_default_for_the_setup_form()
    {
        await using var ui = new UiFixture();

        var (status, body) = await ui.GetAsync("/api/pipelines");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(PipelineRegistry.All.Count, body.GetProperty("pipelines").GetArrayLength());
        Assert.Equal(PipelineRegistry.DefaultId, body.GetProperty("current").GetString());
    }

    // ----- saving -----

    [Fact]
    public async Task Saving_the_full_pipeline_is_refused_with_the_reason_and_the_config_is_unchanged()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var path = Path.Combine(ui.Workspace.ProjectFolder("demo"), "autopilot.json");
        var before = File.ReadAllText(path);
        var draft = await LoadDraftAsync(ui);
        draft["pipeline"] = PipelineRegistry.Full;

        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(body.GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains("cannot run yet", StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public async Task An_unknown_pipeline_is_refused_with_the_known_ids_and_the_config_is_unchanged()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var path = Path.Combine(ui.Workspace.ProjectFolder("demo"), "autopilot.json");
        var before = File.ReadAllText(path);
        var draft = await LoadDraftAsync(ui);
        draft["pipeline"] = "nonsense";

        var (status, body) = await ui.SendAsync(HttpMethod.Put, "/api/projects/demo/setup", draft);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var problem = Assert.Single(body.GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains("pipeline", StringComparison.Ordinal)).GetString()!;
        Assert.Contains(string.Join(", ", PipelineRegistry.Ids), problem, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(path));
    }

    // ----- the draft of the setup form -----

    [Fact]
    public void A_new_draft_defaults_to_the_default_pipeline_and_the_choice_reaches_the_new_config()
    {
        Assert.Equal(PipelineRegistry.DefaultId, new ProjectDraft().Pipeline);
        Assert.Equal(PipelineRegistry.DefaultId, ProjectDraft.FromConfig(new AutopilotConfig(), "k", "k", "f", "local").Pipeline);

        var config = (new ProjectDraft { Pipeline = PipelineRegistry.Full }).ApplyTo(new AutopilotConfig());

        Assert.Equal(PipelineRegistry.Full, config.Pipeline);
    }

    [Fact]
    public async Task A_project_created_with_the_full_pipeline_is_refused()
    {
        await using var ui = new UiFixture();
        var draft = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(ui.Draft()))!.AsObject();
        draft["pipeline"] = PipelineRegistry.Full;

        var (status, body) = await ui.PostAsync("/api/projects", draft);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(body.GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains("cannot run yet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_project_created_with_an_unknown_pipeline_is_refused()
    {
        await using var ui = new UiFixture();
        var draft = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(ui.Draft()))!.AsObject();
        draft["pipeline"] = "nonsense";

        var (status, body) = await ui.PostAsync("/api/projects", draft);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains(body.GetProperty("problems").EnumerateArray(), p => p.GetString()!.Contains("nonsense", StringComparison.Ordinal));
    }

    // ----- the pages -----

    [Fact]
    public void The_setup_form_and_the_settings_page_show_one_select_with_the_description_and_the_steps()
    {
        var choice = Wwwroot("js", "pipelinechoice.js");
        var form = Wwwroot("js", "setupform.js");

        Assert.Contains("pipelineField(draft)", form, StringComparison.Ordinal);
        Assert.Contains("h('select'", choice, StringComparison.Ordinal);
        Assert.Contains("pipeline.description", choice, StringComparison.Ordinal);
        Assert.Contains("pipeline.steps.map", choice, StringComparison.Ordinal);
        Assert.Contains("'change'", choice, StringComparison.Ordinal);
        Assert.Contains("draft.pipeline = select.value", choice, StringComparison.Ordinal);
        Assert.DoesNotContain("checkbox", choice, StringComparison.Ordinal);
        // The settings page builds step 5 from the same list, so it gets the same field.
        Assert.Contains("def.build(draft,", Wwwroot("js", "settings.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_pool_header_line_shows_the_pipeline_name()
    {
        var pool = Wwwroot("js", "pool.js");

        Assert.Contains("/pipelines`", pool, StringComparison.Ordinal);
        Assert.Contains("Pipeline: ${pipelineName}", pool, StringComparison.Ordinal);
        Assert.Contains("c.currentName", pool, StringComparison.Ordinal);
    }

    [Fact]
    public void The_pool_header_pipeline_name_follows_the_theme_tokens_and_the_source_gives_the_name()
    {
        var css = Wwwroot("app.css");
        var line = css.Split('\n').Single(l => l.StartsWith(".pool-pipeline ", StringComparison.Ordinal));
        // A token, never a literal colour: it follows light and dark.
        Assert.Contains("var(--text)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("#", line, StringComparison.Ordinal);

        var choices = PipelineChoices.Build(PipelineRegistry.DefaultId);
        Assert.Equal(PipelineRegistry.Get(PipelineRegistry.DefaultId).Name, choices.CurrentName);
        Assert.Equal(PipelineRegistry.Get(PipelineRegistry.DefaultId).Name, PipelineChoices.Build(null).CurrentName);
    }

    [Fact]
    public void The_styles_use_tokens_and_the_select_is_44px_on_the_phone()
    {
        var css = Wwwroot("app.css");
        var start = css.IndexOf("/* Pipeline choice (task 459)", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var block = css[start..css.IndexOf(".pipeline-steps li::marker", start, StringComparison.Ordinal)];

        Assert.Contains(".pipeline-details", block, StringComparison.Ordinal);
        Assert.Contains("var(--raised)", block, StringComparison.Ordinal);
        // --h-control is 44px in the touch / phone block, so the select follows it.
        Assert.Contains(".pipeline-choice select { min-height: var(--h-control); }", block, StringComparison.Ordinal);
        Assert.Contains("--h-control: 44px", css, StringComparison.Ordinal);
        Assert.DoesNotContain("#", block, StringComparison.Ordinal);
    }
}
