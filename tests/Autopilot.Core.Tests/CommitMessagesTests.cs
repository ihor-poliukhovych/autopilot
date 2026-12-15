using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests;

public sealed class CommitMessagesTests
{
    private static WorkItem Item(string title, params string[] labels) => new("185", title, "body", labels);

    [Theory]
    [InlineData("bug", "fix")]
    [InlineData("Docs", "docs")]
    [InlineData("test", "test")]
    [InlineData("refactor", "refactor")]
    [InlineData("perf", "perf")]
    [InlineData("ci", "ci")]
    [InlineData("build", "build")]
    [InlineData("maintenance", "chore")]
    [InlineData("chore", "chore")]
    [InlineData("enhancement", "feat")]
    public void Labels_choose_the_type(string label, string type) =>
        Assert.Equal(type, CommitMessages.TypeFor([label]));

    [Fact]
    public void Every_subject_autopilot_writes_itself_passes_the_commit_msg_hook()
    {
        var hook = new Regex(HookPattern());
        var longBranch = "autopilot/" + new string('x', 90);
        string[] messages =
        [
            CommitMessages.MergeBase("main", "autopilot/1072"),
            CommitMessages.MergeBase("origin/Release-8.1.0", longBranch),
            CommitMessages.Rebuild("main", "autopilot/1072", "autopilot/1072-attempt-2"),
            CommitMessages.Rebuild("main", longBranch, "autopilot/1072-attempt-2"),
            CommitMessages.EvalSnapshot,
        ];
        foreach (var message in messages)
        {
            var first = message.Split('\n')[0];
            Assert.Matches(hook, first);
            Assert.False(first.EndsWith('.'));
        }

        Assert.Contains("autopilot/1072-attempt-2", CommitMessages.Rebuild("main", "autopilot/1072", "autopilot/1072-attempt-2"));
    }

    [Fact]
    public void No_labels_means_feat_and_bug_wins_over_docs()
    {
        Assert.Equal("feat", CommitMessages.TypeFor([]));
        Assert.Equal("fix", CommitMessages.TypeFor(["docs", "bug"]));
    }

    [Theory]
    [InlineData("scope:core", "core")]
    [InlineData("Scope:Azure DevOps", "azure-devops")]
    [InlineData("scope:", null)]
    [InlineData("area:core", null)]
    public void Scope_comes_from_a_scope_label(string label, string? scope) =>
        Assert.Equal(scope, CommitMessages.ScopeFor(["bug", label]));

    [Fact]
    public void Conventional_message_has_type_scope_lowercase_subject_and_refs_footer()
    {
        var message = CommitMessages.Build("conventional", Item("Triage and implement silently use a stale local base branch", "bug", "scope:core"), 1);

        Assert.Equal(
            "fix(core): triage and implement silently use a stale local base branch\n\nRefs: #185",
            message);
    }

    [Fact]
    public void Task_id_is_never_in_the_first_line_and_no_trailer_is_added()
    {
        var message = CommitMessages.Build(null, Item("Add a thing"), 1);

        Assert.StartsWith("feat: add a thing", message);
        Assert.DoesNotContain("185", message.Split('\n')[0]);
        Assert.DoesNotMatch(new Regex("co-authored-by|generated (by|with)", RegexOptions.IgnoreCase), message);
    }

    [Fact]
    public void Long_titles_are_cut_at_a_word_so_the_first_line_fits()
    {
        var title = "Make the pool master report every parked task with the reason and the category in the summary file";
        var first = CommitMessages.Subject(Item(title, "scope:workspace")).Split('\n')[0];

        Assert.True(first.Length <= 72, first);
        Assert.StartsWith("feat(workspace): make the pool master report", first);
        Assert.True(title.ToLowerInvariant().Contains(first["feat(workspace): ".Length..], StringComparison.Ordinal), first);
        Assert.False(first.EndsWith(' '));
    }

    [Fact]
    public void A_title_without_spaces_is_cut_hard()
    {
        var first = CommitMessages.Subject(Item(new string('a', 200)));

        Assert.Equal(72, first.Length);
    }

    [Fact]
    public void Odd_titles_are_cleaned()
    {
        Assert.Equal("fix: crash on start", CommitMessages.Subject(Item("  `Crash` on start.  ", "bug")).Replace("`", string.Empty).Replace("  ", " "));
        Assert.Equal("feat: update", CommitMessages.Subject(Item("***")));
        Assert.Equal("feat: first second", CommitMessages.Subject(Item("First\r\nsecond.")));
    }

    [Fact]
    public void Review_round_keeps_type_and_scope()
    {
        var message = CommitMessages.Build("conventional", Item("Anything", "bug", "scope:cli"), 2);

        Assert.Equal("fix(cli): address review findings\n\nRefs: #185", message);
    }

    [Fact]
    public void Plain_style_keeps_the_old_format_and_no_pull_request_title()
    {
        var item = Item("Fix the cart total", "bug");

        Assert.Equal("185: Fix the cart total", CommitMessages.Build(CommitStyles.Plain, item, 1));
        Assert.Equal("185: address review findings", CommitMessages.Build(CommitStyles.Plain, item, 2));
        Assert.Null(CommitMessages.PullRequestTitle(CommitStyles.Plain, item));
    }

    [Fact]
    public void Pull_request_title_is_the_commit_subject()
    {
        var item = Item("Fix the cart total", "bug");

        Assert.Equal("fix: fix the cart total", CommitMessages.PullRequestTitle(CommitStyles.Conventional, item));
        Assert.Equal(CommitMessages.Subject(item), CommitMessages.Build(CommitStyles.Conventional, item, 1).Split('\n')[0]);
    }

    [Fact]
    public void Commit_style_defaults_to_conventional_and_is_validated()
    {
        Assert.Equal(CommitStyles.Conventional, new AutopilotConfig().CommitStyle);
        Assert.Equal(CommitStyles.Plain, ConfigLoader.Parse("""{ "commitStyle": "plain" }""").CommitStyle);
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig { CommitStyle = CommitStyles.Plain }));
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { CommitStyle = "fancy" }), p => p.Contains("commitStyle", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Triage and implement silently use a stale local base branch", "bug")]
    [InlineData("Add a SQLite project registry with a very long explanation that goes on and on", "enhancement")]
    [InlineData("42 things to do", "docs")]
    [InlineData("Ünïcode first letter and `backticks`", "chore")]
    [InlineData("", "bug")]
    public void Messages_pass_the_repository_commit_msg_hook_pattern(string title, string label)
    {
        var pattern = new Regex(HookPattern());
        foreach (var round in new[] { 1, 2 })
        {
            var first = CommitMessages.Build("conventional", Item(title, label, "scope:core"), round).Split('\n')[0];

            Assert.Matches(pattern, first);
            Assert.False(first.EndsWith('.'));
        }
    }

    [Fact]
    public void Id_conventional_puts_the_task_id_first_and_drops_the_refs_footer()
    {
        var item = Item("Keep the last green run", "bug", "scope:gate");

        Assert.Equal("#185 fix(gate): keep the last green run", CommitMessages.Build(CommitStyles.IdConventional, item, 1));
        Assert.Equal("#185 fix(gate): address review findings", CommitMessages.Build(CommitStyles.IdConventional, item, 2));
        Assert.Equal("#185 chore: save unfinished work", CommitMessages.Unfinished(CommitStyles.IdConventional, "185"));
        Assert.Equal("#185 fix(gate): keep the last green run", CommitMessages.PullRequestTitle(CommitStyles.IdConventional, item));
        Assert.Equal("#185 docs(design): add the mockup for task 185", CommitMessages.Mockup(CommitStyles.IdConventional, item));
        Assert.Equal("#185 test: failing tests for Keep the last green run", CommitMessages.FailingTests(CommitStyles.IdConventional, item));
    }

    [Fact]
    public void Conventional_and_plain_keep_their_spec_red_test_and_unfinished_messages()
    {
        var item = Item("Keep the last green run", "bug");

        Assert.Equal("docs(design): add the mockup for task 185\n\nRefs: #185", CommitMessages.Mockup(CommitStyles.Conventional, item));
        Assert.Equal("test: failing tests for Keep the last green run\n\nRefs: #185", CommitMessages.FailingTests(CommitStyles.Conventional, item));
        Assert.Equal("chore: save unfinished work\n\nRefs: #185", CommitMessages.Unfinished(CommitStyles.Conventional, "185"));
        Assert.Equal("185: mockup for Keep the last green run", CommitMessages.Mockup(CommitStyles.Plain, item));
        Assert.Equal("185: failing tests for Keep the last green run", CommitMessages.FailingTests(CommitStyles.Plain, item));
    }

    [Fact]
    public void Id_conventional_cuts_a_long_title_so_the_whole_first_line_fits()
    {
        var item = new WorkItem("12345", "Make the pool master report every parked task with the reason and the category in the summary file", "body", ["scope:workspace"]);

        foreach (var first in new[]
        {
            CommitMessages.Build(CommitStyles.IdConventional, item, 1),
            CommitMessages.PullRequestTitle(CommitStyles.IdConventional, item)!,
            CommitMessages.FailingTests(CommitStyles.IdConventional, item),
        })
        {
            Assert.True(first.Length <= CommitMessages.MaxFirstLine, first);
            Assert.StartsWith("#12345 ", first, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', first);
            Assert.False(first.EndsWith(' '));
        }
    }

    [Fact]
    public void An_id_that_is_not_a_task_id_gets_no_prefix()
    {
        Assert.Equal(string.Empty, CommitMessages.IdPrefix(CommitStyles.IdConventional, "kb/updates"));
        Assert.Equal(string.Empty, CommitMessages.IdPrefix(CommitStyles.Conventional, "185"));
        Assert.Equal("#185 ", CommitMessages.IdPrefix(CommitStyles.IdConventional, "185"));
    }

    [Fact]
    public void Id_conventional_is_a_valid_style()
    {
        Assert.Equal(CommitStyles.IdConventional, ConfigLoader.Parse("""{ "commitStyle": "id-conventional" }""").CommitStyle);
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig { CommitStyle = CommitStyles.IdConventional }));
    }

    [Theory]
    [InlineData("Triage and implement silently use a stale local base branch", "bug")]
    [InlineData("Add a SQLite project registry with a very long explanation that goes on and on", "enhancement")]
    [InlineData("Ünïcode first letter and `backticks`", "chore")]
    [InlineData("", "bug")]
    public void Id_conventional_messages_pass_the_hook_and_the_pull_request_title_check(string title, string label)
    {
        var hook = new Regex(HookPattern());
        var prTitle = new Regex(PrTitlePattern());
        var item = new WorkItem("784", title, "body", [label, "scope:core"]);
        var firstLines = new[]
        {
            CommitMessages.Build(CommitStyles.IdConventional, item, 1),
            CommitMessages.Build(CommitStyles.IdConventional, item, 2),
            CommitMessages.Unfinished(CommitStyles.IdConventional, "784"),
            CommitMessages.Mockup(CommitStyles.IdConventional, item),
            CommitMessages.FailingTests(CommitStyles.IdConventional, item),
        }.Select(m => m.Split('\n')[0]);

        foreach (var first in firstLines)
        {
            Assert.Matches(hook, first);
            Assert.False(first.EndsWith('.'));
        }

        Assert.Matches(prTitle, CommitMessages.PullRequestTitle(CommitStyles.IdConventional, item)!);
        Assert.Matches(prTitle, CommitMessages.PullRequestTitle(CommitStyles.Conventional, item)!);
    }

    /// <summary>The pattern the repository's pull request title check uses, read from <c>.github/workflows/pr-title.yml</c>.</summary>
    internal static string PrTitlePattern() =>
        ReadPattern(Path.Combine(".github", "workflows", "pr-title.yml"));

    private static string HookPattern() =>
        ReadPattern(Path.Combine(".githooks", "commit-msg"));

    private static string ReadPattern(string relativePath)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, relativePath);
            if (File.Exists(file))
            {
                var line = File.ReadAllLines(file).Select(l => l.Trim()).First(l => l.StartsWith("pattern='", StringComparison.Ordinal));
                return line["pattern='".Length..^1];
            }
        }

        throw new FileNotFoundException($"The repository's {relativePath} was not found above the test folder.");
    }
}
