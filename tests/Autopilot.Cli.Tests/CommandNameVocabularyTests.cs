namespace Autopilot.Cli.Tests;

/// <summary>#810: every top-level command name and alias is a Word in docs/VOCABULARY.md and takes --help.</summary>
public sealed class CommandNameVocabularyTests
{
    [Fact]
    public void Every_command_name_and_alias_is_a_word_in_the_glossary_and_takes_help()
    {
        var words = Words(File.ReadAllLines(FindGlossary()));
        var root = CliApp.CreateRootCommand(new CliContext(TextReader.Null, new StringWriter(), new StringWriter()));
        var names = root.Subcommands
            .SelectMany(command => command.Aliases.Prepend(command.Name), (command, name) => (Command: command, Name: name))
            .ToList();

        // One from BackendCommands.Create and the two added after it, so a cut-short tree does not pass.
        foreach (var expected in new[] { "pool", "hook", "mcp" })
        {
            Assert.Contains(names, n => n.Name == expected);
        }

        var missing = names.Select(n => n.Name).Where(name => !words.Contains(name)).ToList();
        Assert.True(
            missing.Count == 0,
            $"Commands missing from docs/VOCABULARY.md: {string.Join(", ", missing)}. Add an `Available` row for each.");

        Assert.All(names, n =>
        {
            var parsed = root.Parse([n.Name, "--help"]);
            Assert.Empty(parsed.Errors);
            Assert.Same(n.Command, parsed.CommandResult.Command);
        });
    }

    /// <summary>The first cell of every table row.</summary>
    private static HashSet<string> Words(IEnumerable<string> lines) =>
        lines.Where(line => line.StartsWith('|'))
            .Select(line => line.Split('|')[1].Trim())
            .ToHashSet(StringComparer.Ordinal);

    private static string FindGlossary()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "docs", "VOCABULARY.md");
            if (File.Exists(path))
            {
                return path;
            }
        }

        Assert.Fail($"No folder at or above {AppContext.BaseDirectory} contains docs/VOCABULARY.md.");
        return string.Empty;
    }
}
