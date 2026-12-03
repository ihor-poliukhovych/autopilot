using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

// The add-project wizard page: its structure in wizard.js and its touch / phone rules in app.css.
public sealed class WizardPageTests
{
    private static string Asset(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine([dir.FullName, "src", "Autopilot.Web", "wwwroot", .. parts]);
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static string Wizard() => Asset("js", "wizard.js");
    private static string Css() => Regex.Replace(Asset("app.css"), @"\s+", " ");

    [Fact]
    public void Both_create_buttons_read_add_this_project()
    {
        var js = Wizard();
        Assert.DoesNotContain("Create the project", js);
        // one on the review page, two on the advanced summary (all checks passed, and the choice for a repository without a passing build)
        Assert.Equal(3, Regex.Matches(js, Regex.Escape("'primary', type: 'button', disabled: true }, 'Add this project'")).Count);
    }

    [Fact]
    public void Wizard_keeps_the_folder_step_review_sections_and_advanced_view()
    {
        var js = Wizard();
        Assert.Contains("h('div', { class: 'wizard' })", js);
        Assert.Contains("'aria-label': 'Repository folder or git URL'", js);
        Assert.Contains("'Analyze the folder'", js);
        foreach (var section in new[] { "section('Project',", "section('Build and test',", "section('Paths',", "section('Task source',", "h('h2', {}, 'Checks')" })
            Assert.Contains(section, js);
        Assert.DoesNotContain("evidenceBox", js); // the evidence is a tooltip on a small badge now
        Assert.Contains("detectedBadge(", Asset("js", "setupform.js"));
        Assert.Contains("'Run the checks again'", js);
        Assert.Contains("'Show everything on one page'", js);
        Assert.Contains("'Go through the settings step by step'", js);
        Assert.Contains("function drawAdvanced()", js);
        Assert.Contains("function drawSummary()", js);
        Assert.Contains("connectAzureDevOps(draft, { analysis, wizard: true, onSourceChange })", js);
    }

    [Fact]
    public void Task_source_is_one_radio_choice_with_the_detected_option_labelled()
    {
        var form = Asset("js", "setupform.js");
        Assert.Contains("h('input', { type: 'radio', name: 'task-source', value, checked: draft.taskSource === value })", form);
        Assert.Contains("radio('local', 'Local tasks',", form);
        Assert.Contains("radio('azure-devops', 'Azure DevOps',", form);
        Assert.Contains("where ? badge('detected', 'info') : null", form);
        Assert.Contains("${guess.organizationUrl.value} / ${guess.project.value} / ${guess.repository.value}", form);
        Assert.Contains("role: 'radiogroup'", form);
        // the choice sets the draft at once and tells the page, which checks the task source again
        Assert.Contains("draft.taskSource = value;", form);
        Assert.Contains("ctx.onSourceChange(value)", form);
    }

    [Fact]
    public void Wizard_defaults_to_local_tasks_and_has_no_connect_buttons()
    {
        var js = Wizard();
        var connect = Asset("js", "connect.js");
        Assert.Contains("draft.taskSource = 'local';", js);
        Assert.Contains("if (wizard) return STEPS[3].build(draft, { mode: 'new', analysis, onSourceChange });", connect);
        Assert.DoesNotContain("No, keep local tasks", connect);
        Assert.DoesNotContain("No, keep local tasks", js);
        Assert.DoesNotContain("'Connect Azure DevOps'", js);
        // the settings page of a local project still offers connecting
        Assert.Contains("'Connect Azure DevOps')", connect);
    }

    [Fact]
    public void Changing_the_task_source_reruns_its_checks_and_marks_old_results_out_of_date()
    {
        var js = Wizard();
        Assert.Contains("await runChecks(4, draft, sourceResults)", js);
        Assert.Contains("badge('Out of date', 'warn')", Asset("js", "setupform.js"));
        Assert.Contains("markOutdated(results", js);
        Assert.Contains("onSourceChange: () => run()", js);
    }

    // The page runs in Node (tests/Autopilot.Web.Tests/js/wizard-harness.mjs); without Node each test returns.
    private static System.Text.Json.JsonElement? Page(string scenario) => TasksHarness.Run(scenario, "wizard-harness.mjs");

    [Fact]
    public void The_wizard_opens_step_by_step_with_a_progress_strip_and_the_result_below_the_fields()
    {
        if (Page("views") is not { } r) return;
        var d = r.GetProperty("defaultSteps");
        Assert.True(d.GetProperty("stepCount").GetBoolean());
        Assert.Equal("[\"1. Folder\",\"2. Build and test\",\"3. Paths\",\"4. Task source\",\"5. Agent\",\"6. Conventions\",\"7. Repository assets\",\"8. Style facts\",\"9. Summary\"]", d.GetProperty("strip").GetRawText());
        Assert.True(d.GetProperty("link").GetBoolean());
        Assert.False(d.GetProperty("addButton").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, d.GetProperty("stored").ValueKind); // nothing is stored until a person chooses
        Assert.Equal(0, d.GetProperty("checks").GetInt32());
        var below = r.GetProperty("resultBelowFields");
        Assert.True(below.GetProperty("hasResult").GetBoolean());
        Assert.True(below.GetProperty("nextIsButtons").GetBoolean());
        var failing = r.GetProperty("failing");
        Assert.True(failing.GetProperty("stillStep2").GetBoolean());
        Assert.True(failing.GetProperty("shown").GetBoolean());
    }

    [Fact]
    public void A_value_set_by_a_change_event_alone_is_kept_when_switching_views()
    {
        if (Page("name-kept-on-change-event") is not { } r) return;
        Assert.Equal("Motionly", r.GetProperty("review").GetString());
        Assert.Equal("Motionly", r.GetProperty("back").GetString());
    }

    [Fact]
    public void Every_step_tab_opens_its_step_and_analyze_again_reads_the_same_folder()
    {
        if (Page("tabs-and-analyze-again") is not { } r) return;
        Assert.Equal("[\"1. Folder\",\"2. Build and test\",\"3. Paths\",\"4. Task source\",\"5. Agent\",\"6. Conventions\",\"7. Repository assets\",\"8. Style facts\",\"9. Summary\"]", r.GetProperty("tabs").GetRawText());
        Assert.True(r.GetProperty("onStep3").GetBoolean());
        Assert.Equal(2, r.GetProperty("analyzed").GetInt32());
        Assert.Equal("Demo", r.GetProperty("displayName").GetString()); // the edit is dropped
        Assert.False(r.GetProperty("folderStep").GetBoolean());          // and the folder is not asked for again
        Assert.Equal("[true,true]", r.GetProperty("buttons").GetRawText());
        Assert.True(r.GetProperty("noCheckThis").GetBoolean());
    }

    [Fact]
    public void Switching_views_keeps_the_draft_the_results_and_remembers_the_view()
    {
        if (Page("views") is not { } r) return;
        var review = r.GetProperty("review");
        Assert.Equal("Kept name", review.GetProperty("displayName").GetString());
        Assert.True(review.GetProperty("backLink").GetBoolean());
        Assert.Equal("review", review.GetProperty("stored").GetString());
        var back = r.GetProperty("back");
        Assert.Equal("Kept name", back.GetProperty("displayName").GetString());
        Assert.True(back.GetProperty("passedStrip").GetBoolean());
        Assert.True(back.GetProperty("lastResult").GetBoolean());
        Assert.Equal("steps", back.GetProperty("stored").GetString());
    }

    [Fact]
    public void The_summary_links_to_a_failing_step_instead_of_a_disabled_button()
    {
        if (Page("views-summary") is not { } r) return;
        var ok = r.GetProperty("allPass");
        Assert.True(ok.GetProperty("addEnabled").GetBoolean());
        Assert.False(ok.GetProperty("todo").GetBoolean());
        var links = r.GetProperty("links");
        Assert.Equal(1, links.GetArrayLength());
        Assert.StartsWith("3. ", links[0].GetString());
        Assert.False(r.GetProperty("addButton").GetBoolean());
        Assert.True(r.GetProperty("reason").GetBoolean());
        Assert.True(r.GetProperty("jumped").GetProperty("onStep3").GetBoolean());
        Assert.True(r.GetProperty("jumped").GetProperty("failureShown").GetBoolean());
    }

    [Fact]
    public void A_new_draft_opens_in_the_stored_view_and_in_step_by_step_without_one_or_without_storage()
    {
        if (Page("views-new-draft") is not { } r) return;
        Assert.True(r.GetProperty("first").GetBoolean());
        Assert.True(r.GetProperty("inReview").GetBoolean());
        Assert.True(r.GetProperty("noneStored").GetBoolean());
        Assert.True(r.GetProperty("switched").GetBoolean());
    }

    [Fact]
    public void Editing_a_field_after_the_checks_marks_the_results_out_of_date_and_disables_create()
    {
        if (Page("review-outdated-and-running") is not { } r) return;
        var afterRun = r.GetProperty("afterRun");
        Assert.False(afterRun.GetProperty("outdated").GetBoolean());
        Assert.True(afterRun.GetProperty("createEnabled").GetBoolean());
        Assert.True(afterRun.GetProperty("round").GetBoolean());
        var afterEdit = r.GetProperty("afterEdit");
        Assert.True(afterEdit.GetProperty("outdated").GetBoolean());
        Assert.True(afterEdit.GetProperty("editedText").GetBoolean());
        Assert.True(afterEdit.GetProperty("shownRound").GetBoolean()); // the old results stay, marked
        Assert.False(afterEdit.GetProperty("createEnabled").GetBoolean());
        Assert.Equal(1, r.GetProperty("markers").GetInt32()); // a second edit adds no second marker
        Assert.True(r.GetProperty("greyed").GetBoolean());
        Assert.True(afterEdit.GetProperty("noPassedVerdict").GetBoolean()); // no "All checks passed" next to "Out of date"

        // "Run the checks again" clears the marker and, once the run passed, enables Create again.
        var done = r.GetProperty("done");
        Assert.False(done.GetProperty("outdated").GetBoolean());
        Assert.True(done.GetProperty("createEnabled").GetBoolean());
        Assert.True(done.GetProperty("round").GetBoolean());
    }

    [Fact]
    public void Create_on_the_review_page_is_disabled_while_the_checks_run()
    {
        if (Page("review-outdated-and-running") is not { } r) return;
        var during = r.GetProperty("during");
        Assert.True(during.GetProperty("createDisabled").GetBoolean());
        Assert.True(during.GetProperty("createIgnored").GetBoolean());
        var edited = r.GetProperty("editedDuringRun");
        Assert.True(edited.GetProperty("duringEditCreateDisabled").GetBoolean());
        Assert.True(edited.GetProperty("round").GetBoolean());
        Assert.True(edited.GetProperty("outdated").GetBoolean());       // results of a run that started before the edit
        Assert.False(edited.GetProperty("createEnabled").GetBoolean());
    }

    [Fact]
    public void The_progress_line_shows_the_elapsed_time_and_the_timer_stops_when_the_run_ends()
    {
        if (Page("review-outdated-and-running") is not { } r) return;
        var during = r.GetProperty("during");
        Assert.True(during.GetProperty("start").GetBoolean());
        Assert.Equal(1, during.GetProperty("timers").GetInt32());
        Assert.True(during.GetProperty("after5").GetBoolean());
        Assert.True(during.GetProperty("after80").GetBoolean());
        var done = r.GetProperty("done");
        Assert.False(done.GetProperty("checking").GetBoolean());
        Assert.Equal(0, done.GetProperty("timers").GetInt32());
        Assert.True(done.GetProperty("stillNoChecking").GetBoolean());
    }

    [Fact]
    public void Create_on_the_summary_page_cannot_be_pressed_while_its_checks_run()
    {
        if (Page("summary-running") is not { } r) return;
        Assert.True(r.GetProperty("onSummary").GetBoolean());
        Assert.True(r.GetProperty("firstRunDisabled").GetBoolean());
        Assert.True(r.GetProperty("firstRunElapsed").GetBoolean());
        Assert.True(r.GetProperty("firstRunElapsed12").GetBoolean());
        Assert.True(r.GetProperty("enabledAfterPass").GetBoolean());
        Assert.Equal(0, r.GetProperty("timersAfter").GetInt32());
        Assert.True(r.GetProperty("disabledWhileCreateChecks").GetBoolean());
        Assert.Equal(0, r.GetProperty("projectsDuring").GetInt32());
        Assert.Equal(1, r.GetProperty("projectsAfter").GetInt32());
    }

    [Theory]
    [InlineData("review-create-posting", true)]
    [InlineData("summary-create-posting", false)]
    public void Create_stays_disabled_until_the_project_is_created_and_a_second_press_sends_nothing(string scenario, bool hasRecheck)
    {
        if (Page(scenario) is not { } r) return;
        Assert.True(r.GetProperty("enabledBefore").GetBoolean());
        Assert.Equal(1, r.GetProperty("projectsPosting").GetInt32());
        Assert.True(r.GetProperty("createDisabledWhilePosting").GetBoolean());
        if (hasRecheck) Assert.True(r.GetProperty("recheckDisabledWhilePosting").GetBoolean());
        Assert.Equal(0, r.GetProperty("secondPressChecks").GetInt32());
        Assert.Equal(1, r.GetProperty("secondPressProjects").GetInt32());
        Assert.Equal(1, r.GetProperty("projectsAfter").GetInt32());
        Assert.Equal(1, r.GetProperty("goes").GetArrayLength());
    }

    [Theory]
    [InlineData(".wizard button, .wizard input:not([type=\"checkbox\"]):not([type=\"radio\"]), .wizard select { min-height: var(--h-control); }")]
    [InlineData(".wizard .evidence > summary, .wizard .evidence-row, .wizard .check-row, .wizard .radio-line { min-height: var(--h-control); }")]
    [InlineData("@media (max-width: 640px) { .wizard button, .wizard input:not([type=\"checkbox\"]):not([type=\"radio\"]), .wizard select, .wizard .steps li { min-height: var(--h-touch); }")]
    [InlineData(".wizard .card { padding: var(--sp-12); max-width: 100%; }")]
    [InlineData(".wizard .row { flex-direction: column; align-items: stretch; }")]
    [InlineData(".wizard .grid, .wizard .form-grid { grid-template-columns: minmax(0, 1fr); }")]
    [InlineData(".wizard .wizard-summary { grid-template-columns: minmax(0, 1fr); }")]
    public void App_css_has_the_wizard_touch_and_phone_rules(string rule) =>
        Assert.Contains(rule, Css());

    [Fact]
    public void Wizard_view_styles_use_tokens_only()
    {
        var css = Css();
        Assert.Contains(".wizard .summary-todo li { display: flex; flex-wrap: wrap; align-items: center; gap: var(--sp-8); min-height: var(--h-control); }", css);
        Assert.Contains(".wizard .step-count { margin: 0 0 var(--sp-4); font-size: var(--fs-sm); }", css);
        Assert.Contains(".wizard .view-link", css);
    }

    [Fact]
    public void Touch_query_raises_the_wizard_control_token_to_44px() =>
        Assert.Matches(@"@media \(pointer: coarse\), \(max-width: 640px\) \{ :root \{[^}]*--h-control: 44px;", Css());

    [Fact]
    public void Wizard_css_uses_no_hard_coded_colours()
    {
        var css = Asset("app.css");
        var start = css.IndexOf("/* add-project wizard", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = css.IndexOf("/* stat */", start, StringComparison.Ordinal);
        var block = css[start..end];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(", block);
    }

    [Fact]
    public void The_review_has_a_sticky_result_bar_that_jumps_to_the_failed_check_and_reuses_a_fresh_pass()
    {
        var js = Wizard();
        Assert.Contains("'data-part': 'review-result'", js);
        Assert.Contains("'data-part': 'goto-failed'", js);
        Assert.Contains("el.classList.add('focus')", js);
        Assert.Contains("scrollIntoView", js);
        // the first Add click trusts a pass that ran on this visit on the same values
        Assert.Contains("(freshAt === edits || (coveredAt === edits && choice.checked())) && ready() ? last.get(6) : await check()", js);
        Assert.Contains("Prefer one setting at a time?", js);
        var css = Css();
        Assert.Contains(".wizard .review-result { position: sticky; top: 0;", css);
        Assert.Contains(".wizard fieldset { min-width: 0;", css);
    }
}
