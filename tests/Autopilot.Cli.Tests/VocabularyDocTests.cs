using System.Text.RegularExpressions;

namespace Autopilot.Cli.Tests;

/// <summary>docs/VOCABULARY.md must keep up with the real command tree and the UI tabs.</summary>
public sealed class VocabularyDocTests
{
    private sealed record Row(string Section, string Word, string Meaning, string Today, string Status);

    private static readonly string[] Sections = ["Commands", "Modes", "Stages", "Roles", "Review depth", "Places", "States", "Current names"];

    private static readonly Dictionary<string, string[]> ProposalWords = new()
    {
        ["Commands"] = ["ship", "steward", "review", "park", "approve", "observe", "inbox", "policy explain"],
        ["Modes"] = ["Observe", "Suggest", "Act"],
        ["Stages"] = ["Review", "Fix", "Approve"],
        ["Roles"] = ["Triager", "Builder", "Reviewer", "Steward", "Judge", "Pool master"],
        ["Review depth"] = ["Quick", "Standard", "Deep"],
        ["Places"] = ["Pipeline", "Inbox", "Actions", "Automations", "Agents", "Insights", "Pool", "Releases"],
        ["States"] = ["Parked", "Ready to merge", "Shipped"],
    };

    [Fact]
    public void Every_section_has_a_table_with_the_four_columns()
    {
        var text = Read("docs", "VOCABULARY.md").ReplaceLineEndings("\n");
        foreach (var section in Sections)
        {
            Assert.Matches($@"(?m)^## {section}\n(?:(?!## |\|).*\n)*\| Word \| Meaning \(one sentence\) \| Today \| Status \|\n", text);
            Assert.Contains(Rows(), r => r.Section == section);
        }
    }

    [Fact]
    public void Every_proposal_word_is_listed()
    {
        var rows = Rows();
        foreach (var (section, words) in ProposalWords)
        {
            foreach (var word in words)
            {
                Assert.Single(rows, r => r.Section == section && r.Word == word);
            }
        }
    }

    [Fact]
    public void Status_is_Available_or_Planned_and_planned_rows_name_their_tasks()
    {
        var rows = Rows();
        Assert.All(rows, r => Assert.Contains(r.Status, new[] { "Available", "Planned" }));
        Assert.All(rows.Where(r => r.Status == "Planned"), r => Assert.Matches(@"^—( · task \d+)*$", r.Today));
        Assert.All(rows.Where(r => r.Status == "Available"), r => Assert.DoesNotContain("—", r.Today));
        Assert.All(rows.Where(r => r.Section == "Modes"), r => Assert.Equal("— · task 205", r.Today));
        Assert.All(rows.Where(r => r.Section == "Stages"), r => Assert.Equal("— · task 201 · task 203", r.Today));
        Assert.All(rows.Where(r => r.Section == "Review depth"), r => Assert.Equal("— · task 186", r.Today));
        Assert.Equal("— · task 197", rows.Single(r => r.Section == "Places" && r.Word == "Insights").Today);
    }

    [Fact]
    public void States_say_who_merges()
    {
        var states = Rows().Where(r => r.Section == "States").ToDictionary(r => r.Word, r => r.Meaning);
        Assert.Contains("never merged automatically", states["Ready to merge"]);
        Assert.Contains("merged by a person", states["Shipped"]);
    }

    [Fact]
    public void Every_top_level_command_is_available_and_mapped()
    {
        var rows = Rows();
        var commands = Root().Subcommands.Select(c => c.Name).ToList();
        Assert.Contains("pool", commands); // from BackendCommands.Create
        foreach (var name in commands)
        {
            foreach (var section in new[] { "Commands", "Current names" })
            {
                Assert.Contains(rows, r => r.Section == section && r.Word == name && r.Today == $"`autopilot {name}`" && r.Status == "Available");
            }
        }
    }

    [Fact]
    public void Every_ui_tab_is_available_and_mapped()
    {
        var script = Read("src", "Autopilot.Web", "wwwroot", "js", "app.js");
        var array = Regex.Match(script, @"const TABS = \[(.*?)\];", RegexOptions.Singleline).Groups[1].Value;
        var tabs = Regex.Matches(array, @"\['[^']+',\s*'([^']+)'").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(tabs);

        var rows = Rows();
        foreach (var tab in tabs)
        {
            Assert.Contains(rows, r => r.Section == "Places" && r.Word == tab && r.Today == "UI tab" && r.Status == "Available");
            Assert.Contains(rows, r => r.Section == "Current names" && r.Word == tab && r.Today == $"UI tab {tab}" && r.Status == "Available");
        }
    }

    [Fact]
    public void Current_names_point_to_glossary_words()
    {
        var rows = Rows();
        var words = rows.Where(r => r.Section != "Current names").Select(r => r.Word).ToHashSet(StringComparer.Ordinal);
        Assert.All(rows.Where(r => r.Section == "Current names"), r => Assert.Contains(r.Word, words));
    }

    [Fact]
    public void No_planned_word_is_a_command_or_an_alias()
    {
        var planned = Rows().Where(r => r.Section == "Commands" && r.Status == "Planned").Select(r => r.Word).ToList();
        var names = Root().Subcommands.SelectMany(c => c.Aliases.Append(c.Name)).ToList();
        Assert.Empty(names.Intersect(planned, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Root_description_ends_with_the_words_line()
    {
        Assert.Equal(
            "Autopilot runs a Claude Code agent over your backlog behind a merge gate written in code. A person approves every merge.\nWords: docs/VOCABULARY.md",
            Root().Description);

        var output = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["--help"], new CliContext(TextReader.Null, output, output)));
        Assert.Contains("Words: docs/VOCABULARY.md", output.ToString());
    }

    [Theory]
    [InlineData("CLI.md")]
    [InlineData("UI.md")]
    public void Guides_link_to_the_glossary(string file) =>
        Assert.Single(Regex.Matches(Read("docs", file), @"\]\(VOCABULARY\.md\)"));

    private static System.CommandLine.RootCommand Root() =>
        CliApp.CreateRootCommand(new CliContext(TextReader.Null, new StringWriter(), new StringWriter()));

    private static List<Row> Rows()
    {
        var rows = new List<Row>();
        var section = string.Empty;
        foreach (var line in Read("docs", "VOCABULARY.md").ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                section = line[3..].Trim();
            }
            // Only the glossary sections; other tables of the page (the stepper's sub-steps) have their own columns.
            else if (Sections.Contains(section) && line.StartsWith('|') && !line.StartsWith("|---", StringComparison.Ordinal))
            {
                var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
                Assert.Equal(4, cells.Length);
                if (cells[0] != "Word")
                {
                    rows.Add(new Row(section, cells[0], cells[1], cells[2], cells[3]));
                }
            }
        }

        return rows;
    }

    private static string Read(params string[] path)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine([dir!.FullName, .. path]));
    }
}
