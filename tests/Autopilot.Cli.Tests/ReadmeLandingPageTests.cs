using System.Text.Json;
using Autopilot.Web;

namespace Autopilot.Cli.Tests;

/// <summary>
/// The README top is the product landing page; what it claims must match the code.
/// </summary>
public sealed class ReadmeLandingPageTests
{
    [Fact]
    public void Landing_page_comes_before_the_agent_section_and_names_the_pipeline_steps_of_the_code()
    {
        var readme = ReadmeAgentSectionTests.ReadmeText();
        var agents = readme.IndexOf("## For agents using this repository", StringComparison.Ordinal);
        Assert.True(agents > 0);
        var top = readme[..agents];

        foreach (var step in PipelineSteps.Steps.Where(s => s != "Start" && s != "Done"))
        {
            Assert.Contains($"**{step}**", top);
        }

        foreach (var word in new[] { "Spec", "mockup", "slice", "review", "gate", "Autopilot mode", "Try it in 5 minutes" })
        {
            Assert.Contains(word, top, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Landing_page_names_every_page_of_the_ui()
    {
        var top = ReadmeAgentSectionTests.Section(ReadmeAgentSectionTests.ReadmeText(), "## The pages");
        foreach (var page in new[] { "Inbox", "Tasks", "Pipeline", "Pool", "Knowledge", "Settings" })
        {
            Assert.Contains($"| **{page}** |", top);
        }
    }

    [Fact]
    public void Landing_page_models_match_the_defaults_in_models_json()
    {
        var json = File.ReadAllText(Path.Combine(ReadmeAgentSectionTests.RepoRoot(), "src", "Autopilot.Core", "Prompts", "models.json"));
        var defaults = JsonDocument.Parse(json).RootElement.GetProperty("defaults");
        var section = ReadmeAgentSectionTests.Section(ReadmeAgentSectionTests.ReadmeText(), "## Models per role");

        foreach (var (role, label) in new[] { ("triage", "Triage"), ("master", "Pool master"), ("implementer", "Implementer"), ("reviewer", "Reviewer") })
        {
            var id = defaults.GetProperty(role).GetProperty("model").GetString()!;
            var family = id.Split('-')[1]; // claude-opus-5-5 -> opus
            var row = section.Split('\n').Single(l => l.StartsWith($"| {label} |", StringComparison.Ordinal));
            Assert.Contains(char.ToUpperInvariant(family[0]) + family[1..], row);
        }
    }

    [Fact]
    public void Landing_page_review_rounds_match_the_default_pipeline()
    {
        var simple = Autopilot.Core.Pipeline.PipelineRegistry.Get(Autopilot.Core.Pipeline.PipelineRegistry.DefaultId);
        var review = simple.Stages.Single(s => s.Id == "review").Steps.Single();
        Assert.Equal("2", review.Parameters["rounds"]);
        Assert.Contains("up to two review rounds", ReadmeAgentSectionTests.ReadmeText());
    }

    [Fact]
    public void Every_image_the_readme_shows_exists_in_the_repository()
    {
        var readme = ReadmeAgentSectionTests.ReadmeText();
        var images = System.Text.RegularExpressions.Regex.Matches(readme, @"\]\((docs/images/[^)\s]+)\)").Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.True(images.Count >= 11, "The README gallery shows the five pages in two themes and a phone screenshot.");
        foreach (var image in images)
        {
            Assert.True(File.Exists(Path.Combine(ReadmeAgentSectionTests.RepoRoot(), image)), $"README.md shows {image}, which does not exist.");
        }
    }
}
