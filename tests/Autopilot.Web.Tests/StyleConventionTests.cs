using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// #920: the page takes its look from app.css. A script sets no constant inline style (a computed one, such as a width from a
/// template value, is fine), and app.css holds a colour literal only in a token definition (a custom property). The two lists
/// below hold what is left; they only shrink: an entry that no longer matches anything fails the test.
/// </summary>
public sealed class StyleConventionTests
{
    // A constant style string: 'x', "x" or a template without ${ }.
    private static readonly Regex StyleString = new(@"(?<![\w$.])style\s*:\s*(?:'(?<v>(?:\\.|[^'\\])*)'|""(?<v>(?:\\.|[^""\\])*)""|`(?<v>(?:\\.|[^`\\$]|\$(?!\{))*)`)", RegexOptions.Compiled);
    private static readonly Regex Colour = new(@"#[0-9a-fA-F]{3,8}\b|\brgba?\(|\bhsla?\(", RegexOptions.Compiled);

    // file | style string. Each is a value for a custom property or one that would make a scroll container (NavigationLayoutTests).
    private static readonly string[] StyleAllowList =
    [
        "knowledge-tree.js | --depth:0",      // tree depth of a group row: a number the CSS multiplies
        "knowledge-tree.js | --depth:1",
        "pool.js | flex:1",                   // an empty progress bar: the same property as flex:${n} of its siblings
        "synclog.js | overflow-x: auto",      // a class with overflow-x: auto would be one more inner scroll container
    ];

    // selector | property: a colour that is not a token, and cannot be one.
    private static readonly string[] ColourAllowList =
    [
        ".ps-mark | background",              // hsl(var(--ps-hue) ...): the hue is set per project by the script
    ];

    internal static List<string> StaticStyles(IEnumerable<(string File, string Text)> scripts, IReadOnlyCollection<string> allowed) =>
        scripts.SelectMany(s => StyleString.Matches(s.Text).Select(m => $"{s.File} | {m.Groups["v"].Value}"))
            .Where(x => !allowed.Contains(x)).Distinct().ToList();

    internal static List<string> Colours(CssSheet sheet, IReadOnlyCollection<string> allowed) =>
        sheet.Rules.SelectMany(r => r.Declarations
                .Where(d => !d.Property.StartsWith("--", StringComparison.Ordinal) && Colour.IsMatch(d.Value))
                .SelectMany(d => r.Selectors.Select(s => $"{s} | {d.Property}")))
            .Where(x => !allowed.Contains(x)).Distinct().ToList();

    private static List<(string File, string Text)> Scripts()
    {
        var folder = Path.GetDirectoryName(WwwrootFiles.FullPath("app.css"))!;
        return Directory.EnumerateFiles(Path.Combine(folder, "js"), "*.js", SearchOption.AllDirectories)
            .Select(f => (Path.GetFileName(f), File.ReadAllText(f))).ToList();
    }

    [Fact]
    public void A_script_sets_no_constant_inline_style_unless_it_is_listed()
    {
        var found = StaticStyles(Scripts(), StyleAllowList);
        Assert.True(found.Count == 0, "Use a class in app.css instead of a constant style:\n" + string.Join("\n", found));
        Assert.Equal(["new.js | color:red"], StaticStyles([("new.js", "h('b', { style: 'color:red' })")], StyleAllowList));
        Assert.Empty(StaticStyles([("new.js", "h('i', { style: `width:${pct}%` }, a); h('b', { style: `--depth:${d}` })")], StyleAllowList));
    }

    [Fact]
    public void Every_style_list_entry_still_matches_something()
    {
        var scripts = Scripts();
        var present = scripts.SelectMany(s => StyleString.Matches(s.Text).Select(m => $"{s.File} | {m.Groups["v"].Value}")).ToHashSet();
        Assert.True(StyleAllowList.All(present.Contains), "Remove from the list: " + string.Join(", ", StyleAllowList.Where(e => !present.Contains(e))));
    }

    [Fact]
    public void App_css_holds_a_colour_only_in_a_token_definition_unless_it_is_listed()
    {
        var sheet = CssSheet.Load();
        var found = Colours(sheet, ColourAllowList);
        Assert.True(found.Count == 0, "Make a token of the colour (in :root and both dark blocks):\n" + string.Join("\n", found));
        var bad = CssSheet.Parse(".a { color: #fff; --ok: #000; } .b { box-shadow: 0 0 1px rgba(0, 0, 0, .5); }");
        Assert.Equal([".a | color", ".b | box-shadow"], Colours(bad, []));

        var present = Colours(sheet, []).ToHashSet();
        Assert.True(ColourAllowList.All(present.Contains), "Remove from the list: " + string.Join(", ", ColourAllowList.Where(e => !present.Contains(e))));
    }
}
