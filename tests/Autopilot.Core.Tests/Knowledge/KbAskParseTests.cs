using System.Text.Json;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Tests.Knowledge;

/// <summary>The sources of an Ask answer are checked against the repository, the home folder and the knowledge folder (issue 965).</summary>
public sealed class KbAskParseTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private string Repo => Path.Combine(_base, "repo");
    private string Home => Path.Combine(_base, "home");
    private string Notes => Path.Combine(_base, "notes");

    public KbAskParseTests()
    {
        Write(Repo, "docs/knowledge/gate.md", "---\ntitle: The gate\nkind: feature\n---\nGate text.\n");
        Write(Repo, "docs/knowledge/rules/shared.md", "---\ntitle: Project shared\nkind: rule\n---\nProject wins.\n");
        Write(Home, "knowledge/rules/home-only.md", "---\ntitle: Home only\nkind: rule\n---\nHome text.\n");
        Write(Home, "knowledge/rules/shared.md", "---\ntitle: Home shared\nkind: rule\n---\nHome shared.\n");
        Write(Notes, "plan.md", "---\ntitle: The plan\nkind: note\n---\nPlan text.\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_base, true); } catch (IOException) { }
    }

    private static void Write(string root, string rel, string text)
    {
        var file = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private IReadOnlyList<KbAskSource> Sources(KbAskPlaces places, params string[] cited)
    {
        var json = JsonSerializer.Serialize(new { state = "answered", answer = "A [1].", sources = cited });
        var run = new AgentRunResult(true, json, null, 1, TokenUsage.Zero, TimeSpan.Zero, "sonnet", null);
        return KbAsk.Parse(run, Repo, 1, places).Sources;
    }

    [Fact]
    public void A_repository_home_and_folder_source_that_exists_is_listed_with_title_and_kind_from_the_loaded_entry()
    {
        var sources = Sources(new KbAskPlaces(true, Home, Notes), "docs/knowledge/gate.md", "home/rules/home-only.md", "folder/plan.md");

        Assert.Equal(["docs/knowledge/gate.md", "home/rules/home-only.md", "folder/plan.md"], sources.Select(s => s.Path));
        Assert.Equal(["The gate", "Home only", "The plan"], sources.Select(s => s.Title));
        Assert.Equal(["feature", "rule", "note"], sources.Select(s => s.Kind));
    }

    [Fact]
    public void A_repository_home_and_folder_source_that_does_not_exist_is_dropped()
    {
        var places = new KbAskPlaces(true, Home, Notes);

        Assert.Empty(Sources(places, "docs/knowledge/none.md", "home/rules/none.md", "folder/none.md", "folder/../plan.md"));
    }

    [Fact]
    public void Home_false_drops_a_home_source_and_no_knowledge_folder_drops_a_folder_source()
    {
        var cited = new[] { "home/rules/home-only.md", "folder/plan.md", "docs/knowledge/gate.md" };

        Assert.Equal(["folder/plan.md", "docs/knowledge/gate.md"], Sources(new KbAskPlaces(false, Home, Notes), cited).Select(s => s.Path));
        Assert.Equal(["home/rules/home-only.md", "docs/knowledge/gate.md"], Sources(new KbAskPlaces(true, Home, null), cited).Select(s => s.Path));
    }

    [Fact]
    public void A_project_entry_that_overrides_a_home_entry_wins_and_the_home_path_is_not_listed()
    {
        var sources = Sources(new KbAskPlaces(true, Home, Notes), "home/rules/shared.md", "docs/knowledge/rules/shared.md");

        Assert.Equal(["docs/knowledge/rules/shared.md"], sources.Select(s => s.Path));
        Assert.Equal(["Project shared"], sources.Select(s => s.Title));
    }
}
