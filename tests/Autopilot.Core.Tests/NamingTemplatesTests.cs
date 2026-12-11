using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests;

public sealed class NamingTemplatesTests
{
    private static WorkItem Item(string title = "Add Retry to the Upload client!", params string[] labels) => new("185", title, "body", labels);

    private static AutopilotConfig Config(string? branch = null, string? commit = null, string? pr = null) =>
        new() { BranchTemplate = branch, CommitTemplate = commit, PrTitleTemplate = pr };

    /// <summary>Placeholders: id, slug from the title, type from the labels (default feat), one-line title, unknown text left alone.</summary>
    [Theory]
    [InlineData("task/task-{id}", "Add Retry to the Upload client!", "", "task/task-185")]
    [InlineData("t/{id}-{slug}", "Add Retry to the Upload client!", "", "t/185-add-retry-to-the-upload-client")]
    [InlineData("{type}/{id}", "x", "bug", "fix/185")]
    [InlineData("{type}", "Add Retry to the Upload client!", "", "feat")]
    [InlineData("{title}", "a\r\nb", "", "a b")]
    [InlineData("{nope}-{id}", "Add Retry to the Upload client!", "", "{nope}-185")]
    public void Placeholders_are_rendered(string template, string title, string labels, string expected)
    {
        var item = Item(title, labels.Length == 0 ? Array.Empty<string>() : labels.Split(','));
        Assert.Equal(expected, NamingTemplates.Render(template, item, null));
    }

    [Fact]
    public void Placeholder_slug_is_cut_and_never_empty()
    {
        Assert.True(NamingTemplates.Slug(new string('a', 100)).Length <= NamingTemplates.MaxSlugLength);
        Assert.Equal("change", NamingTemplates.Slug("!!!"));
    }

    [Fact]
    public void Placeholder_subject_is_the_title_in_round_one_and_the_review_subject_later()
    {
        var config = Config(commit: "#{id} {subject}");
        Assert.Equal("#185 Add Retry to the Upload client!", NamingTemplates.Commit(config, Item(), 1));
        Assert.Equal("#185 address review findings", NamingTemplates.Commit(config, Item(), 2));
    }

    [Fact]
    public void Default_branch_is_the_prefix_and_id()
    {
        Assert.Equal("autopilot/185", NamingTemplates.Branch(new AutopilotConfig(), Item()));
        Assert.Equal("work/185", NamingTemplates.Branch(new AutopilotConfig { BranchPrefix = "work/" }, Item()));
    }

    [Theory]
    [InlineData("conventional")]
    [InlineData("plain")]
    public void Default_commit_equals_CommitMessages(string style)
    {
        var item = Item("Fix the parser", "bug", "scope:core");
        var config = new AutopilotConfig { CommitStyle = style };
        Assert.Equal(CommitMessages.Build(style, item, 1), NamingTemplates.Commit(config, item, 1));
        Assert.Equal(CommitMessages.Build(style, item, 2), NamingTemplates.Commit(config, item, 2));
    }

    [Theory]
    [InlineData("Fix the parser", "[autopilot] Fix the parser")]
    [InlineData("two\r\nlines", "[autopilot] two lines")]
    [InlineData("", "[autopilot] change")]
    public void Default_pr_title_is_autopilot_prefix_and_title(string title, string expected) =>
        Assert.Equal(expected, NamingTemplates.PullRequestTitle(new AutopilotConfig(), Item(title)));

    [Fact]
    public void Configured_templates_are_used()
    {
        var config = Config("task/task-{id}", "#{id} {subject}", "#{id} {subject}");
        Assert.Equal("task/task-185", NamingTemplates.Branch(config, Item()));
        Assert.Equal("#185 Add Retry to the Upload client!", NamingTemplates.PullRequestTitle(config, Item()));
    }

    [Fact]
    public void Unset_templates_load_unchanged_and_are_valid()
    {
        Assert.Null(new AutopilotConfig().BranchTemplate);
        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig()), p => p.Contains("Template", StringComparison.Ordinal));
        Assert.DoesNotContain("Template", ConfigLoader.Serialize(new AutopilotConfig()), StringComparison.Ordinal);
    }

    [Fact]
    public void Valid_templates_pass() =>
        Assert.DoesNotContain(ConfigLoader.Validate(Config("task/task-{id}", "#{id} {subject}", "{type}: {title}")), p => p.Contains("Template", StringComparison.Ordinal));

    [Fact]
    public void Branch_template_without_id_is_reported()
    {
        var problems = ConfigLoader.Validate(Config(branch: "task/{slug}"));
        Assert.Contains(problems, p => p.StartsWith("branchTemplate", StringComparison.Ordinal) && p.Contains("{id}", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_placeholder_is_reported_with_the_setting_name()
    {
        var problems = ConfigLoader.Validate(Config(commit: "{id} {bogus}"));
        Assert.Contains(problems, p => p.StartsWith("commitTemplate", StringComparison.Ordinal) && p.Contains("{bogus}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("{id")]
    [InlineData("id}")]
    [InlineData("{{id}")]
    public void Unbalanced_brace_is_reported(string template)
    {
        var problems = ConfigLoader.Validate(Config(pr: template));
        Assert.Contains(problems, p => p.StartsWith("prTitleTemplate", StringComparison.Ordinal) && p.Contains("unbalanced", StringComparison.Ordinal));
    }

    [Fact]
    public void Pipeline_commit_uses_the_commit_template_in_both_rounds()
    {
        var config = Config(commit: "{type}: {subject} #{id}");
        Assert.Equal("feat: Add Retry to the Upload client! #185", NamingTemplates.Commit(config, Item(), 1));
        Assert.Equal("feat: address review findings #185", NamingTemplates.Commit(config, Item(), 2));
    }

    /// <summary>The slice title makes the first line in every style; a multi-line one becomes one line, an empty one falls back.</summary>
    [Theory]
    [InlineData("id-conventional", null, "Add the\r\n list ", "#185 fix(core): add the list")]
    [InlineData("conventional", null, "Add the list", "fix(core): add the list\n\nRefs: #185")]
    [InlineData("plain", null, "Add the list", "185: Add the list")]
    [InlineData("plain", null, "  \n ", "185: Fix the parser")]
    [InlineData("id-conventional", null, "", "#185 fix(core): fix the parser")]
    [InlineData("plain", "#{id} {subject}", "Add the list", "#185 Add the list")]
    public void Slice_commit_first_line_comes_from_the_slice_title(string style, string? template, string slice, string expected)
    {
        var config = new AutopilotConfig { CommitStyle = style, CommitTemplate = template };
        Assert.Equal(expected, NamingTemplates.SliceCommit(config, Item("Fix the parser", "bug", "scope:core"), slice));
    }

    [Theory]
    [InlineData("id-conventional", null)]
    [InlineData("conventional", null)]
    [InlineData("plain", null)]
    [InlineData("plain", "{type}: {subject} (#{id})")]
    public void Slice_commit_first_line_is_cut_at_a_word(string style, string? template)
    {
        var config = new AutopilotConfig { CommitStyle = style, CommitTemplate = template };
        var first = NamingTemplates.SliceCommit(config, Item(), string.Join(' ', Enumerable.Repeat("words", 30))).Split('\n')[0];

        Assert.True(first.Length <= CommitMessages.MaxFirstLine, first);
        Assert.Contains("ords words", first, StringComparison.Ordinal);
        Assert.EndsWith(template is null ? "words" : "words (#185)", first, StringComparison.Ordinal);
    }

    [Fact]
    public void Pull_request_title_override_renders_the_template_over_the_commit_style()
    {
        var config = new AutopilotConfig { CommitStyle = CommitStyles.Conventional, PrTitleTemplate = "#{id} {title}" };
        Assert.Equal("#185 Add Retry to the Upload client!", NamingTemplates.PullRequestTitleOverride(config, Item()));
    }

    [Fact]
    public void Pull_request_title_override_without_a_template_follows_the_commit_style()
    {
        var item = Item("Fix the cart total", "bug");
        Assert.Equal(CommitMessages.PullRequestTitle(CommitStyles.Conventional, item),
            NamingTemplates.PullRequestTitleOverride(new AutopilotConfig { CommitStyle = CommitStyles.Conventional }, item));
        Assert.Null(NamingTemplates.PullRequestTitleOverride(new AutopilotConfig { CommitStyle = CommitStyles.Plain }, item));
    }

    [Fact]
    public void Pull_request_title_override_ignores_a_blank_template()
    {
        Assert.Null(NamingTemplates.PullRequestTitleOverride(new AutopilotConfig { CommitStyle = CommitStyles.Plain, PrTitleTemplate = "  " }, Item()));
    }

    [Theory]
    [InlineData("Add a Sign out button", "feat: [FE] Add a Sign out button #185")]
    [InlineData("[FE] Add a Sign out button", "feat: [FE] Add a Sign out button #185")]
    [InlineData("[fe]   Add a Sign out button", "feat: [FE] Add a Sign out button #185")]
    [InlineData("[BE] Add a Sign out button", "feat: [FE] [BE] Add a Sign out button #185")]
    public void A_tag_the_title_already_starts_with_is_not_added_twice(string title, string expected)
    {
        var config = Config(commit: "{type}: [FE] {title} #{id}", pr: "{type}: [FE] {title} #{id}");
        Assert.Equal(expected, NamingTemplates.Commit(config, Item(title), 1));
        Assert.Equal(expected, NamingTemplates.PullRequestTitle(config, Item(title)));
    }
}
