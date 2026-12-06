using System.Text.RegularExpressions;

namespace Autopilot.Cli.Tests;

/// <summary>docs/CLI.md "Reporting from a script" only documents commands and options that exist.</summary>
public sealed class FeedbackDocsTests
{
    private static string ReadSection()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "CLI.md")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir.FullName, "docs", "CLI.md"));
        var start = text.IndexOf("## Reporting from a script", StringComparison.Ordinal);
        Assert.True(start >= 0, "docs/CLI.md has no section 'Reporting from a script'.");
        return text[start..];
    }

    [Fact]
    public async Task Documented_feedback_commands_and_options_exist()
    {
        var section = ReadSection();
        var verbs = Regex.Matches(section, @"autopilot feedback (add|confirm|list|show)\b").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Equivalent(new[] { "add", "confirm", "list", "show" }, verbs);

        foreach (var verb in verbs)
        {
            var output = new StringWriter();
            var exit = await CliApp.RunAsync(["feedback", verb, "--help"], new CliContext(new StringReader(string.Empty), output, new StringWriter()));
            Assert.Equal(0, exit);
            foreach (var option in Regex.Matches(section, @"autopilot feedback " + verb + @"[^\r\n]*").SelectMany(l => Regex.Matches(l.Value, @"--[a-z-]+")).Select(m => m.Value).Distinct())
            {
                Assert.Contains(option, output.ToString());
            }
        }

        Assert.DoesNotContain("--yes", Regex.Replace(section, @"no `--yes`[^\r\n]*|There is no `--yes`", string.Empty));
    }
}
