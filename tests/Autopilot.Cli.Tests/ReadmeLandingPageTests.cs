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
        var overview = ReadmeAgentSectionTests.DocText("OVERVIEW.md");

        foreach (var step in PipelineSteps.Steps.Where(s => s != "Done"))
        {
            Assert.Contains($"**{step}**", overview);
            Assert.Contains(step, top);
        }

        foreach (var word in new[] { "Spec", "mockup", "slice", "review", "gate" })
        {
            Assert.Contains(word, overview, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var word in new[] { "gate", "Autopilot mode", "Try it in 5 minutes", "off by default", "A person merges", "Claude subscription", ".NET 10" })
        {
            Assert.Contains(word, top, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Landing_page_names_every_page_of_the_ui()
    {
        var top = ReadmeAgentSectionTests.Section(ReadmeAgentSectionTests.DocText("OVERVIEW.md"), "## The pages");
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
        var section = ReadmeAgentSectionTests.Section(ReadmeAgentSectionTests.DocText("OVERVIEW.md"), "## Models per role");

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
        Assert.Contains("up to two review rounds", ReadmeAgentSectionTests.DocText("OVERVIEW.md"));
    }

    [Fact]
    public void Every_image_the_readme_shows_exists_in_the_repository()
    {
        var images = new List<string>();
        images.AddRange(System.Text.RegularExpressions.Regex.Matches(ReadmeAgentSectionTests.ReadmeText(), @"\]\((?:https://raw\.githubusercontent\.com/ihor-poliukhovych/autopilot/main/)?(docs/images/[^)\s]+)\)").Select(m => m.Groups[1].Value));
        var gallery = System.Text.RegularExpressions.Regex.Matches(ReadmeAgentSectionTests.DocText("UI.md"), @"\]\((images/readme-[^)\s]+)\)").Select(m => "docs/" + m.Groups[1].Value).Distinct().ToList();
        Assert.True(gallery.Count >= 11, "The screenshots section of docs/UI.md shows the five pages in two themes and a phone screenshot.");
        images.AddRange(gallery);
        Assert.NotEmpty(images);
        foreach (var image in images.Distinct())
        {
            Assert.True(File.Exists(Path.Combine(ReadmeAgentSectionTests.RepoRoot(), image)), $"{image} is shown in the README or docs/UI.md and does not exist.");
        }
    }

    [Fact]
    public void Readme_images_use_absolute_urls_on_a_domain_nuget_org_trusts()
    {
        // NuGet.org does not render relative image paths in the package readme.
        var urls = System.Text.RegularExpressions.Regex.Matches(ReadmeAgentSectionTests.ReadmeText(), @"!\[[^\]]*\]\(([^)\s]+)\)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(urls);
        foreach (var url in urls)
        {
            Assert.StartsWith("https://", url);
            var host = new Uri(url).Host;
            Assert.Contains(host, new[] { "raw.githubusercontent.com", "img.shields.io", "github.com" });
        }
    }
}
