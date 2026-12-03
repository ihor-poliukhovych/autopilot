using System.Net;
using Autopilot.Core.Onboarding;

namespace Autopilot.Web.Tests;

/// <summary>Task 321: the read only style facts of a folder for the wizard step "Style facts". Nothing runs a model.</summary>
public sealed class WizardStyleFactsApiTests
{
    [Fact]
    public async Task The_endpoint_returns_the_known_facts_with_their_examples_and_counts_the_unknown()
    {
        await using var ui = new UiFixture();
        File.WriteAllText(Path.Combine(ui.RepoFolder, ".editorconfig"), "root = true\n[*]\nindent_style = space\nindent_size = 4\n");

        var (status, body) = await ui.PostAsync("/api/wizard/style-facts", new { folder = ui.RepoFolder });

        Assert.Equal(HttpStatusCode.OK, status);
        var facts = body.GetProperty("facts").EnumerateArray().ToList();
        var indent = facts.Single(f => f.GetProperty("name").GetString() == "indent_style");
        Assert.Equal("space", indent.GetProperty("value").GetString());
        Assert.True(indent.GetProperty("share").GetDouble() > 0);
        Assert.DoesNotContain(facts, f => f.GetProperty("value").GetString() == StyleFact.Unknown);
        Assert.True(body.GetProperty("unknown").GetInt32() > 0);
    }

    [Fact]
    public async Task A_folder_that_does_not_exist_is_refused()
    {
        await using var ui = new UiFixture();

        var (status, body) = await ui.PostAsync("/api/wizard/style-facts", new { folder = Path.Combine(ui.RepoFolder, "missing-folder") });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("There is no folder", body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_reader_of_a_missing_folder_returns_no_facts()
    {
        Assert.Empty(StyleFactsReader.ReadAll(Path.Combine(Path.GetTempPath(), "ap-no-such-" + Guid.NewGuid().ToString("N"))));
    }
}
