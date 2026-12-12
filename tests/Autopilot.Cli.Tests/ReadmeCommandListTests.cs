namespace Autopilot.Cli.Tests;

/// <summary>
/// The "Command list" section of docs/COMMANDS.md (linked from the README) must name every command the CLI has, so the list cannot drift
/// from the code. When this fails, the message prints the commands that are missing.
/// </summary>
public sealed class ReadmeCommandListTests
{
    private const string SectionHeading = "## Command list";

    [Fact]
    public async Task Readme_command_list_names_every_command_and_subcommand_of_the_cli()
    {
        var paths = await CommandPathsFromHelpAsync();
        Assert.NotEmpty(paths);

        var section = CommandListSection();
        var missing = paths.Where(p => !section.Contains($"`{p}`", StringComparison.Ordinal)).ToList();

        Assert.True(missing.Count == 0,
            "The command list in docs/COMMANDS.md is missing these commands (add each as `autopilot ...` in the "
            + $"\"{SectionHeading}\" section):{Environment.NewLine}{string.Join(Environment.NewLine, missing)}");
    }

    [Fact]
    public async Task Readme_command_list_names_no_command_the_cli_does_not_have()
    {
        var paths = (await CommandPathsFromHelpAsync()).ToHashSet(StringComparer.Ordinal);

        var listed = System.Text.RegularExpressions.Regex.Matches(CommandListSection(), @"`(autopilot(?: [a-z][a-z0-9-]*)*)`")
            .Select(m => m.Groups[1].Value)
            .Where(p => p != "autopilot")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(listed);

        var unknown = listed.Where(p => !paths.Contains(p)).ToList();
        Assert.True(unknown.Count == 0,
            $"The command list in docs/COMMANDS.md names commands the CLI does not have:{Environment.NewLine}{string.Join(Environment.NewLine, unknown)}");
    }

    /// <summary>Runs <c>--help</c> through the public entry point for the root and for each command, depth first.</summary>
    private static async Task<List<string>> CommandPathsFromHelpAsync()
    {
        var all = new List<string>();
        var pending = new Stack<string[]>();
        pending.Push([]);
        while (pending.Count > 0)
        {
            var path = pending.Pop();
            var output = new StringWriter();
            var exit = await CliApp.RunAsync([.. path, "--help"], new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false });
            Assert.True(exit == 0, $"autopilot {string.Join(' ', path)} --help exited with {exit}: {output}");

            foreach (var name in SubcommandNames(output.ToString()))
            {
                string[] child = [.. path, name];
                all.Add("autopilot " + string.Join(' ', child));
                pending.Push(child);
            }
        }

        return all;
    }

    /// <summary>The first word of each line under the "Commands:" heading of a help text.</summary>
    private static IEnumerable<string> SubcommandNames(string help)
    {
        var inCommands = false;
        foreach (var raw in help.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!inCommands)
            {
                inCommands = line.Trim() == "Commands:";
                continue;
            }

            if (line.Length == 0 || !char.IsWhiteSpace(line[0]))
            {
                yield break;
            }

            var word = line.Trim().Split(' ', 2)[0];
            if (word.Length > 0 && char.IsLetter(word[0]))
            {
                yield return word;
            }
        }
    }

    private static string CommandListSection()
    {
        var readme = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "COMMANDS.md"));
        var start = readme.IndexOf(SectionHeading + "\n", StringComparison.Ordinal);
        if (start < 0)
        {
            start = readme.IndexOf(SectionHeading + "\r\n", StringComparison.Ordinal);
        }

        Assert.True(start >= 0, $"docs/COMMANDS.md has no \"{SectionHeading}\" section.");
        var body = start + SectionHeading.Length;
        var next = readme.IndexOf("\n## ", body, StringComparison.Ordinal);
        return next < 0 ? readme[body..] : readme[body..next];
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }
}
