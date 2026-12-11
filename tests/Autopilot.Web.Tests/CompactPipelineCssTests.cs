namespace Autopilot.Web.Tests;

public sealed class CompactPipelineCssTests
{
    private static string Css()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "app.css");
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("app.css");
    }

    // The GoOps look of the Pipeline table and the detail panel (#571, D-055).
    [Theory]
    [InlineData(".plist .sort-head, .plist .prow.g { grid-template-columns: minmax(0, 1fr) 240px 70px; }")]
    [InlineData(".plist .prow.cur, .plist .it.cur { background: var(--sel); box-shadow: inset 4px 0 var(--blue); }")]
    [InlineData(".ap b { width: 20px; height: 2px;")]
    [InlineData(".pipeline-page > .app-layout.pipe-wide > .app-right { display: none; }")]
    [InlineData(".rp-head .train { font-weight: 800; font-size: 30px;")]
    [InlineData(".rp .ptabs { display: flex;")]
    [InlineData(".stepper { display: grid; grid-template-columns: minmax(0, .7fr) repeat(var(--mid, 7), minmax(0, 1fr)) minmax(0, .7fr); column-gap: 0;")]
    [InlineData(".stepper .stage.done:has(+ .stage:not(.done):not(.current):not(.problem):not(.paused))::before { background: linear-gradient(90deg, var(--green) 50%, var(--track) 50%); }")]
    [InlineData(".substeps .sub .sname { display: block; min-width: 0; overflow: hidden; text-overflow: ellipsis; }")]
    [InlineData("@container (max-width: 620px) { .stepper {")]
    [InlineData(".qa li { display: grid; grid-template-columns: 16px minmax(0, 1.1fr) minmax(0, 1fr) 92px;")]
    [InlineData(".qopen { margin-top: 10px; padding: 14px 16px 16px; border: 1px solid var(--amber);")]
    [InlineData(".costs .crow { display: grid; grid-template-columns: minmax(0, 1fr) 160px 80px;")]
    [InlineData(".slog .log-line { display: grid; grid-template-columns: 64px 100px 130px 90px minmax(0, 1fr);")]
    public void Compact_pipeline_rules_are_present(string rule) =>
        Assert.Contains(Normalize(rule), Normalize(Css()));

    private static string Normalize(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ");

    // Task 616: the log's actor and step are not cut with an ellipsis, the cost date stays at phone width.
    [Fact]
    public void Log_actor_and_step_are_not_truncated_and_the_cost_date_stays_on_a_phone()
    {
        var css = Css();
        var actor = System.Text.RegularExpressions.Regex.Match(css, @"\.slog \.log-line \.la \{[^}]*\}").Value;
        var step = System.Text.RegularExpressions.Regex.Match(css, @"\.slog \.log-line \.ls \{[^}]*\}").Value;
        Assert.NotEmpty(actor);
        Assert.NotEmpty(step);
        Assert.DoesNotContain("ellipsis", actor);
        Assert.DoesNotContain("ellipsis", step);
        Assert.DoesNotContain(".costs td.d { display: none; }", Normalize(css));
    }

    [Fact]
    public void Wide_column_is_only_set_on_wide_screens_so_phones_stay_stacked()
    {
        var css = Normalize(Css());
        Assert.Contains("@media (min-width: 761px) { .pipeline-page .app-layout { --left-col: 340px; grid-template-columns: 340px minmax(0, 1fr); } }", css);
        // No unconditional rule may set the 340px column (it would out-rank the 760px stacking rule).
        Assert.DoesNotContain("\n.pipeline-page .app-layout", Css());
    }

    // #411, #413: a sub-step with a log is a button that opens it, and a stage that is not run is not drawn.
    [Fact]
    public void Sub_steps_open_their_log_and_hidden_stages_are_not_drawn()
    {
        string Js(string name)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "js", name);
                if (File.Exists(path)) return File.ReadAllText(path);
                dir = dir.Parent;
            }
            throw new FileNotFoundException(name);
        }
        var pipeline = Js("pipeline.js");
        Assert.Contains("role: canOpen ? 'button' : null", pipeline);
        Assert.Contains("onclick: canOpen ? () => toggleLog(x, li) : null", pipeline);
        Assert.Contains("!s.hidden", pipeline);
        // The dots follow card.visibleSteps now (#439); the harness test in StepDotsTests runs that rule, not this text.
    }
}
