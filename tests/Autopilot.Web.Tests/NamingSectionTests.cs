using System.Net;
using System.Text.Json.Nodes;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Process;

namespace Autopilot.Web.Tests;

public sealed class NamingSectionTests
{
    private static ConventionProposal Detect(IEnumerable<string> commits, IEnumerable<string>? branches = null, IEnumerable<string>? prs = null) =>
        ConventionDetector.Detect(new ConventionInput([.. branches ?? []], [.. commits], prs is null ? null : [.. prs], ["Shop.sln"]));

    private static List<string> Subjects(int matching, int other) =>
    [
        .. Enumerable.Range(1, matching).Select(n => $"feat: [web] change number {n} #{100 + n}"),
        .. Enumerable.Range(1, other).Select(n => $"Merge branch {n}"),
    ];

    [Fact]
    public void Detected_templates_are_marked_detected_and_show_the_match_count()
    {
        var c = Detect(Subjects(27, 3));
        var detected = ProjectProposal.WithConventions(new AutopilotConfig(), c);

        var view = NamingViews.Build(c, detected.BranchTemplate, detected.CommitTemplate, detected.PrTitleTemplate);

        var commit = view.Parts.Single(p => p.Setting == "commitTemplate");
        Assert.Equal("{type}: {subject}", commit.Value);
        Assert.Equal("detected", commit.Marker);
        Assert.Contains("27 of 30 commit subjects match", commit.Evidence);
        Assert.Equal("fix: Add retry to the upload client", commit.Example);
    }

    [Fact]
    public void An_area_tag_that_no_placeholder_can_fill_is_a_warning_and_no_placeholder_is_added()
    {
        var c = Detect(Subjects(27, 3));

        var view = NamingViews.Build(c, null, "{type}: {subject}", null);

        var commit = view.Parts.Single(p => p.Setting == "commitTemplate");
        Assert.Contains(commit.Warnings, w => w.Contains("[web]", StringComparison.Ordinal) && w.Contains("No placeholder", StringComparison.Ordinal));
        Assert.DoesNotContain("area", Autopilot.Core.Git.NamingTemplates.Placeholders);
    }

    [Fact]
    public void Without_a_pattern_the_section_says_so_and_labels_the_value_as_a_default()
    {
        var plain = Detect(["Fix login", "Update readme", "Refactor store", "Add tests", "Tidy up", "More tidy"]);
        var noHistory = Detect([]);

        foreach (var c in new[] { plain, noHistory })
        {
            var view = NamingViews.Build(c, null, null, null);

            Assert.All(view.Parts, p =>
            {
                Assert.Equal("default", p.Marker);
                Assert.Null(p.Value);
                Assert.Contains("default", p.Evidence, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("detected", p.Evidence.Replace("Detected", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
            });
            Assert.Equal("autopilot/42", view.Parts[0].Example);
            Assert.Equal("[autopilot] Add retry to the upload client", view.Parts[2].Example);
        }

        Assert.False(noHistory.HasHistory);
        Assert.NotNull(NamingViews.Build(noHistory, null, null, null).Note);
    }

    [Fact]
    public void The_branch_template_comes_from_remote_branch_names_with_a_count()
    {
        var c = Detect(Subjects(6, 0), branches: ["main", "feature/1-add-a", "feature/2-add-b", "feature/3-add-c", "feature/4-add-d", "hotfix"]);
        var detected = ProjectProposal.WithConventions(new AutopilotConfig(), c);

        var view = NamingViews.Build(c, detected.BranchTemplate, null, null);

        var branch = view.Parts[0];
        Assert.Equal("feature/{id}-{slug}", branch.Value);
        Assert.Equal("detected", branch.Marker);
        Assert.Contains("4 of 5 branch names match", branch.Evidence);
        Assert.Equal("feature/42-add-retry-to-the-upload-client", branch.Example);
    }

    [Fact]
    public void An_edited_template_is_marked_edited_and_its_example_follows_the_edit()
    {
        var c = Detect(Subjects(27, 3));

        var view = NamingViews.Build(c, "task/{id}", "{type}: {subject} #{id}", null);

        Assert.Equal("edited", view.Parts[0].Marker);
        Assert.Equal("task/42", view.Parts[0].Example);
        Assert.Equal("edited", view.Parts[1].Marker);
        Assert.Equal("fix: Add retry to the upload client #42", view.Parts[1].Example);
        Assert.True(view.Valid);
    }

    [Theory]
    [InlineData("task/{slug}", "no {id}")]
    [InlineData("task/{id}-{bogus}", "unknown placeholder {bogus}")]
    [InlineData("task/{id", "unbalanced brace")]
    [InlineData("my branch/{id}", "git refuses")]
    [InlineData("task/{id}..x", "git refuses")]
    [InlineData("task/{id}-{title}", "git refuses")]
    public void An_invalid_branch_template_is_reported_by_the_preview_and_blocks_saving(string template, string expected)
    {
        var preview = SetupService.NamingPreviewOf(new NamingBody(template, null, null));

        Assert.False(preview.Valid);
        Assert.Contains(preview.Parts[0].Problems, p => p.Contains(expected, StringComparison.Ordinal));

        var config = new ProjectDraft { BranchTemplate = template }.ApplyTo(new AutopilotConfig());
        var problems = ConfigLoader.Validate(config).Concat(SetupService.LegalBranchProblems(config)).ToList();
        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_placeholders_in_the_commit_and_title_templates_are_reported()
    {
        var preview = SetupService.NamingPreviewOf(new NamingBody(null, "{id} {nope}", "[x] {gone}"));

        Assert.False(preview.Valid);
        Assert.Contains(preview.Parts[1].Problems, p => p.Contains("{nope}", StringComparison.Ordinal));
        Assert.Contains(preview.Parts[2].Problems, p => p.Contains("{gone}", StringComparison.Ordinal));
        Assert.Empty(preview.Parts[0].Problems);
    }

    [Fact]
    public async Task The_naming_endpoint_gives_examples_and_problems()
    {
        await using var ui = new UiFixture();

        var (status, body) = await ui.PostAsync("/api/wizard/naming", new { branchTemplate = "task/{id}", commitTemplate = "{type}: {subject}", prTitleTemplate = "{bad}" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body.GetProperty("valid").GetBoolean());
        Assert.Equal("task/42", body.GetProperty("parts")[0].GetProperty("example").GetString());
        Assert.Equal("fix: Add retry to the upload client", body.GetProperty("parts")[1].GetProperty("example").GetString());
        Assert.NotEmpty(body.GetProperty("parts")[2].GetProperty("problems").EnumerateArray());
    }

    private static async Task GitAsync(string folder, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, folder);
        Assert.Equal(0, result.ExitCode);
    }

    private static async Task<string> RepoWithHistoryAsync(IEnumerable<string> subjects)
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-naming-" + Guid.NewGuid().ToString("N")[..10], "shop");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Shop.sln"), "");
        await GitAsync(folder, "init", "-q");
        await GitAsync(folder, "config", "user.email", "t@example.com");
        await GitAsync(folder, "config", "user.name", "Test");
        await GitAsync(folder, "config", "commit.gpgsign", "false");
        await GitAsync(folder, "add", ".");
        foreach (var s in subjects)
        {
            await GitAsync(folder, "commit", "-q", "--allow-empty", "-m", s);
        }

        return folder;
    }

    [Fact]
    public async Task Analyze_proposes_the_templates_from_the_history_and_edited_ones_reach_the_saved_config()
    {
        await using var ui = new UiFixture();
        var folder = await RepoWithHistoryAsync(Subjects(8, 2));

        var (status, analyzed) = await ui.PostAsync("/api/wizard/analyze", new { folder });

        Assert.Equal(HttpStatusCode.OK, status);
        var draft = analyzed.GetProperty("draft");
        Assert.Equal("{type}: {subject}", draft.GetProperty("commitTemplate").GetString());
        var commit = analyzed.GetProperty("naming").GetProperty("parts")[1];
        Assert.Equal("detected", commit.GetProperty("marker").GetString());
        Assert.Contains("8 of 10 commit subjects match", commit.GetProperty("evidence").GetString());
        Assert.Equal("default", analyzed.GetProperty("naming").GetProperty("parts")[0].GetProperty("marker").GetString());

        var edited = JsonNode.Parse(draft.GetRawText())!.AsObject();
        edited["writablePaths"] = new JsonArray("src/**");
        edited["branchTemplate"] = "feature/{id}-{slug}";
        edited["commitTemplate"] = "{type}: {subject} #{id}";
        edited["prTitleTemplate"] = "{title} #{id}";
        var (created, createdBody) = await ui.PostAsync("/api/projects", edited);

        Assert.True(created == HttpStatusCode.Created, createdBody.GetRawText());
        var config = ConfigLoader.Load(folder, ui.Workspace.ProjectFolder(edited["key"]!.GetValue<string>()));
        Assert.Equal("feature/{id}-{slug}", config.BranchTemplate);
        Assert.Equal("{type}: {subject} #{id}", config.CommitTemplate);
        Assert.Equal("{title} #{id}", config.PrTitleTemplate);
    }

    [Fact]
    public async Task An_invalid_template_refuses_to_create_the_project_with_a_message()
    {
        await using var ui = new UiFixture();
        var folder = await RepoWithHistoryAsync(Subjects(8, 2));
        var (_, analyzed) = await ui.PostAsync("/api/wizard/analyze", new { folder });
        var edited = JsonNode.Parse(analyzed.GetProperty("draft").GetRawText())!.AsObject();
        edited["branchTemplate"] = "my branch/{slug}";

        var (status, error) = await ui.PostAsync("/api/projects", edited);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var text = string.Join(" ", error.GetProperty("problems").EnumerateArray().Select(p => p.GetString()));
        Assert.Contains("branchTemplate", text);
        Assert.Contains("no {id}", text);
        Assert.False(Directory.Exists(ui.Workspace.ProjectFolder(edited["key"]!.GetValue<string>())) && File.Exists(Path.Combine(ui.Workspace.ProjectFolder(edited["key"]!.GetValue<string>()), "autopilot.json")));
    }

    [Fact]
    public async Task Analyze_of_a_folder_without_history_offers_defaults_labelled_as_defaults()
    {
        await using var ui = new UiFixture();
        var folder = await RepoWithHistoryAsync([]);

        var (_, analyzed) = await ui.PostAsync("/api/wizard/analyze", new { folder });

        var naming = analyzed.GetProperty("naming");
        Assert.False(naming.GetProperty("hasHistory").GetBoolean());
        Assert.All(naming.GetProperty("parts").EnumerateArray(), p => Assert.Equal("default", p.GetProperty("marker").GetString()));
        Assert.Equal(JsonNodeKind.Null, JsonNodeKind.Of(analyzed.GetProperty("draft").GetProperty("branchTemplate")));
    }

    [Fact]
    public void The_draft_round_trips_the_templates_and_blank_means_default()
    {
        var config = new ProjectDraft { BranchTemplate = " task/{id} ", CommitTemplate = "  ", PrTitleTemplate = null }.ApplyTo(new AutopilotConfig());

        Assert.Equal("task/{id}", config.BranchTemplate);
        Assert.Null(config.CommitTemplate);
        Assert.Null(config.PrTitleTemplate);
        Assert.Equal("task/{id}", ProjectDraft.FromConfig(config, "k", "k", "f", "local").BranchTemplate);
    }

    private static class JsonNodeKind
    {
        public static readonly object Null = new();
        public static object Of(System.Text.Json.JsonElement e) => e.ValueKind == System.Text.Json.JsonValueKind.Null ? Null : e;
    }
}
