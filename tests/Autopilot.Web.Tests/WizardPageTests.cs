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
        Assert.Contains("connectAzureDevOps(draft, { analysis, wizard: true })", js);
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
