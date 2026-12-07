using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>#811: every UI tab label is a Word in docs/VOCABULARY.md.</summary>
public sealed class TabLabelVocabularyTests
{
    [Fact]
    public void Every_tab_label_is_a_word_in_the_vocabulary()
    {
        var labels = TabLabels(Read("src/Autopilot.Web/wwwroot/js/app.js"));
        var words = Words(Read("docs/VOCABULARY.md"));

        Assert.True(words.Count > 0, "docs/VOCABULARY.md has no table rows, so there are no Words to check the tab labels against.");
        var missing = labels.Where(label => !words.Contains(label)).ToList();
        Assert.True(
            missing.Count == 0,
            $"Tab labels missing from docs/VOCABULARY.md: {string.Join(", ", missing)}. Add an `Available` row for each to docs/VOCABULARY.md.");
    }

    /// <summary>The second string of each ['id', 'Label', fn] entry of `const TABS`. Never returns an empty list.</summary>
    private static List<string> TabLabels(string appJs)
    {
        const string Changed = "src/Autopilot.Web/wwwroot/js/app.js: the TABS format changed, update this test.";

        var block = Regex.Match(appJs, @"^const TABS = \[(.*?)^\];", RegexOptions.Multiline | RegexOptions.Singleline);
        Assert.True(block.Success, $"No `const TABS = [ ... ];` block found. {Changed}");

        var body = block.Groups[1].Value;
        var labels = Regex.Matches(body, @"\[\s*'[^']*'\s*,\s*'([^']*)'\s*,").Select(m => m.Groups[1].Value).ToList();
        Assert.True(labels.Count > 0, $"No tab labels found in `const TABS`. {Changed}");

        // An entry written another way must not drop out of the check unnoticed.
        var entries = body.Count(c => c == '[');
        Assert.True(labels.Count == entries, $"Only {labels.Count} of {entries} `const TABS` entries have a readable label. {Changed}");
        return labels;
    }

    /// <summary>The first cell of every markdown table row, without the header and separator rows.</summary>
    private static HashSet<string> Words(string markdown) =>
        markdown.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith('|'))
            .Select(line => line.Split('|')[1].Trim())
            .Where(cell => cell != "Word" && cell.Trim('-', ':').Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    private static string Read(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir.FullName, relative));
    }
}
