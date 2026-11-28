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

    [Theory]
    [InlineData(".pipeline-filters .pf { height: 28px;")]
    [InlineData("border-top: 1px solid var(--border)")]
    [InlineData("padding: 6px 10px; box-sizing: border-box; min-height: 77px")]
    [InlineData(".pcard-title { margin: 2px 0 4px; font-size: 13px")]
    [InlineData(".pcard .dot { width: 9px; height: 9px; }")]
    [InlineData(".pcard-strip .btn.sm { min-height: 24px; height: 24px")]
    [InlineData(".pdetail.card { padding: 12px 14px; }")]
    [InlineData(".pdetail-id { font-size: 18px;")]
    [InlineData(".pdetail-title { margin: 0; font-size: 14.5px;")]
    [InlineData(".pdetail-meta { margin: 2px 0 8px; font-size: 11px; }")]
    [InlineData(".stepper .node { width: 14px; height: 14px;")]
    [InlineData(".pdetail table tr { height: 22px; }")]
    [InlineData(".pdetail-log .log-line { font-size: 11px;")]
    public void Compact_pipeline_rules_are_present(string rule) =>
        Assert.Contains(Normalize(rule), Normalize(Css()));

    private static string Normalize(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ");

    [Fact]
    public void Wide_column_is_only_set_on_wide_screens_so_phones_stay_stacked()
    {
        var css = Normalize(Css());
        Assert.Contains("@media (min-width: 761px) { .pipeline-page .app-layout { --left-col: 340px; grid-template-columns: 340px minmax(0, 1fr); } }", css);
        // No unconditional rule may set the 340px column (it would out-rank the 760px stacking rule).
        Assert.DoesNotContain("\n.pipeline-page .app-layout", Css());
    }
}
