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
        // one on the review page, one on the advanced summary
        Assert.Equal(2, Regex.Matches(js, Regex.Escape("'primary', type: 'button', disabled: true }, 'Add this project'")).Count);
    }

    [Fact]
    public void Wizard_keeps_the_folder_step_review_sections_and_advanced_view()
    {
        var js = Wizard();
        Assert.Contains("h('div', { class: 'wizard' })", js);
        Assert.Contains("'aria-label': 'Repository folder'", js);
        Assert.Contains("'Analyze the folder'", js);
        foreach (var section in new[] { "section('Project',", "section('Build and test',", "section('Paths',", "section('Task source',", "h('h2', {}, 'Checks')" })
            Assert.Contains(section, js);
        Assert.Contains("evidenceBox(analysis, group)", js);
        Assert.Contains("'Run the checks again'", js);
        Assert.Contains("'Advanced: go through the settings step by step'", js);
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
        Assert.Contains("badge('Out of date', 'warn')", js);
        Assert.Contains("onSourceChange: () => run()", js);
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
    public void Touch_query_raises_the_wizard_control_token_to_44px() =>
        Assert.Matches(@"@media \(pointer: coarse\), \(max-width: 640px\) \{ :root \{[^}]*--h-control: 44px;", Css());

    [Fact]
    public void Wizard_css_uses_no_hard_coded_colours()
    {
        var css = Asset("app.css");
        var start = css.IndexOf("/* add-project wizard", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = css.IndexOf("/* diff, meter, stat */", start, StringComparison.Ordinal);
        var block = css[start..end];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(", block);
    }
}
