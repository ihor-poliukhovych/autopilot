using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests.Onboarding;

/// <summary>ADR 0105: the auto setup decides naming and repository files from the repository itself. Pure; no git, no files.</summary>
public sealed class ProjectAutoSetupTests
{
    private static ConventionInput History(IEnumerable<string> commits, IEnumerable<string>? branches = null, IEnumerable<string>? files = null) =>
        new([.. branches ?? []], [.. commits], null, [.. files ?? []]);

    private static AutoSetupResult Decide(ConventionInput? history, IReadOnlyList<RepoAsset>? assets = null, Dictionary<string, string>? files = null, AutopilotConfig? config = null, bool chosen = false, Autopilot.Core.Git.GitIdentity? author = null) =>
        ProjectAutoSetup.Decide(config ?? new AutopilotConfig(), new AutoSetupInput(history, assets ?? [], rel => files is not null && files.TryGetValue(rel, out var t) ? t : null, chosen, author));

    private static AutoSetupDecision Of(AutoSetupResult r, string item) => r.Decisions.Single(d => d.Item == item);

    private static RepoAsset Rule(string path, long size = 100) => new(path, size, RepoAssetGroup.RulesAndInstructions);

    [Fact]
    public void Id_subjects_in_the_history_become_the_commit_and_pull_request_templates()
    {
        var commits = Enumerable.Range(1, 8).Select(i => $"#{100 + i} Fix thing {i}")
            .Append("Merged PR 50: #99 Add the login page").Append("Merged PR 51: #98 Remove the old page").Append("Merged PR 52: #97 Rename a field");

        var result = Decide(History(commits));

        Assert.Equal("#{id} {subject}", result.Config.CommitTemplate);
        Assert.Equal("#{id} {title}", result.Config.PrTitleTemplate);
        Assert.Equal(AutoSetupOutcomes.Applied, Of(result, ProjectAutoSetup.ConventionsItem).Outcome);
        Assert.Contains("in 8 of 8", Of(result, ProjectAutoSetup.ConventionsItem).Reason);
    }

    [Fact]
    public void Merge_subjects_do_not_count_as_commits_and_give_pull_request_titles()
    {
        var clean = ProjectAutoSetup.CleanHistory(History(["Merged PR 7: #12 Add x", "Merge branch 'main' into dev", "Add y (#13)", "#14 Fix z"]));

        Assert.Equal(["Add y", "#14 Fix z"], clean.CommitSubjects);
        Assert.Equal(["#12 Add x", "Add y"], clean.PullRequestTitles);
    }

    [Fact]
    public void A_stated_conventional_commits_rule_wins_over_a_plain_history()
    {
        var result = Decide(History(["fixed it", "more work", "update"]), files: new() { ["CONTRIBUTING.md"] = "We use [Conventional Commits](https://www.conventionalcommits.org/)." });

        Assert.Equal("{type}: {subject}", result.Config.CommitTemplate);
        Assert.Contains("CONTRIBUTING.md asks for Conventional Commits", Of(result, ProjectAutoSetup.ConventionsItem).Reason);
    }

    [Fact]
    public void A_mixed_history_keeps_the_defaults_and_says_why_without_asking_a_person()
    {
        var branches = new[] { "bug/1_a", "feature/2_b", "hotfix/x", "fix/y", "chore/z" };
        var result = Decide(History(["fixed it", "#12 Add", "feat: x", "update", "more"], branches));

        Assert.Null(result.Config.BranchTemplate);
        Assert.Null(result.Config.CommitTemplate);
        var d = Of(result, ProjectAutoSetup.ConventionsItem);
        Assert.Equal(AutoSetupOutcomes.Kept, d.Outcome);
        Assert.Contains("defaults are used", d.Reason);
    }

    [Fact]
    public void A_pattern_between_the_ask_and_sure_bands_is_a_question_and_the_item_stays_open()
    {
        var commits = Enumerable.Range(1, 5).Select(i => $"#{i} Fix thing {i}").Concat(Enumerable.Range(1, 5).Select(i => $"plain change {i}"));
        var branches = new[] { "task/1", "task/2", "task/3", "bug/x", "feature/y", "hotfix/z", "fix/q" };

        var result = Decide(History(commits, branches));

        var d = Of(result, ProjectAutoSetup.ConventionsItem);
        Assert.Equal(AutoSetupOutcomes.NeedsPerson, d.Outcome);
        Assert.Contains("commits look like", d.Reason);
        Assert.Contains("#{id} {subject}", d.Reason);
        Assert.Contains("in 5 of 10", d.Reason);
        Assert.Contains("branches look like", d.Reason);
        Assert.Null(result.Config.CommitTemplate);
        Assert.Null(result.Config.BranchTemplate);
    }

    [Fact]
    public void A_sure_pattern_is_applied_while_an_unsure_one_is_asked_about()
    {
        var commits = Enumerable.Range(1, 8).Select(i => $"#{i} Fix thing {i}");
        var branches = new[] { "task/1", "task/2", "task/3", "bug/x", "feature/y", "hotfix/z", "fix/q" };

        var result = Decide(History(commits, branches));

        var d = Of(result, ProjectAutoSetup.ConventionsItem);
        Assert.Equal(AutoSetupOutcomes.NeedsPerson, d.Outcome);
        Assert.Equal("#{id} {subject}", result.Config.CommitTemplate);
        Assert.Contains("Taken from the repository", d.Reason);
        Assert.Contains("branches look like", d.Reason);
        Assert.True(ProjectAutoSetup.Ask < ProjectAutoSetup.Sure);
    }

    [Fact]
    public void A_pattern_below_the_ask_band_keeps_the_default_without_a_question()
    {
        var result = Decide(History(["#1 only one commit"]));

        var d = Of(result, ProjectAutoSetup.ConventionsItem);
        Assert.Equal(AutoSetupOutcomes.Kept, d.Outcome);
        Assert.Contains("defaults are used", d.Reason);
        Assert.Null(result.Config.CommitTemplate);
    }

    [Fact]
    public void Naming_a_person_already_set_is_kept()
    {
        var result = Decide(History(Enumerable.Range(1, 6).Select(i => $"#{i} x")), config: new AutopilotConfig { BranchTemplate = "task/{id}" });

        Assert.Equal("task/{id}", result.Config.BranchTemplate);
        Assert.Null(result.Config.CommitTemplate);
        Assert.Equal(AutoSetupOutcomes.Kept, Of(result, ProjectAutoSetup.ConventionsItem).Outcome);
    }

    [Fact]
    public void No_history_keeps_the_defaults()
    {
        var result = Decide(null);

        Assert.False(result.Changed);
        Assert.Contains("no git history", Of(result, ProjectAutoSetup.ConventionsItem).Reason);
    }

    [Fact]
    public void Rule_files_without_secrets_are_turned_on_and_skills_and_settings_stay_off()
    {
        RepoAsset[] assets = [Rule("CLAUDE.md"), Rule(".claude/rules/testing.md"), new(".claude/skills/s/SKILL.md", 10, RepoAssetGroup.SkillsAndCommands), new(".claude/settings.json", 10, RepoAssetGroup.McpConfigAndSettings)];

        var result = Decide(null, assets, new() { ["CLAUDE.md"] = "Write tests first.", [".claude/rules/testing.md"] = "Use xUnit." });

        Assert.Equal(RepoAssets.Rules, result.Config.RepoAssets);
        var d = Of(result, ProjectAutoSetup.RepoAssetsItem);
        Assert.Equal(AutoSetupOutcomes.Applied, d.Outcome);
        Assert.Contains("stay off", d.Reason);
        Assert.Contains("never applied", d.Reason);
    }

    [Fact]
    public void A_rule_file_with_a_token_needs_a_person_and_nothing_is_turned_on()
    {
        var result = Decide(null, [Rule("CLAUDE.md")], new() { ["CLAUDE.md"] = "Deploy with ghp_abcdefghijklmnopqrstuvwxyz0123456789 please." });

        Assert.Equal(RepoAssets.None, result.Config.RepoAssets);
        var d = Of(result, ProjectAutoSetup.RepoAssetsItem);
        Assert.Equal(AutoSetupOutcomes.NeedsPerson, d.Outcome);
        Assert.Contains("CLAUDE.md", d.Reason);
        Assert.DoesNotContain("ghp_", d.Reason);
    }

    [Theory]
    [InlineData("Secrets: never commit them.")]
    [InlineData("Garmin tokens and passwords are never stored on a server.")]
    [InlineData("Password: ask the owner")]
    [InlineData("token = changeme")]
    [InlineData("API key: see the vault")]
    public void Prose_about_secrets_is_not_a_secret(string text)
    {
        Assert.False(ProjectAutoSetup.HoldsSecret(text));
        var result = Decide(null, [Rule("AGENTS.md")], new() { ["AGENTS.md"] = text });
        Assert.Equal(RepoAssets.Rules, result.Config.RepoAssets);
    }

    [Theory]
    [InlineData("Deploy with ghp_abcdefghijklmnopqrstuvwxyz0123456789 please.")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIabc\n-----END RSA PRIVATE KEY-----")]
    [InlineData("Server=db;Database=x;User ID=sa;Password=abc;")]
    [InlineData("postgres://user:hunter2@db/x")]
    [InlineData("password = Xk29fjQ81mZpL0aa7")]
    [InlineData("api_key: \"A1b2C3d4E5f6G7h8I9\"")]
    [InlineData("Authorization: Bearer abc.def")]
    public void Real_secret_values_are_still_caught(string text)
    {
        Assert.True(ProjectAutoSetup.HoldsSecret(text));
        var result = Decide(null, [Rule("AGENTS.md")], new() { ["AGENTS.md"] = text });
        Assert.Equal(RepoAssets.None, result.Config.RepoAssets);
        Assert.Equal(AutoSetupOutcomes.NeedsPerson, Of(result, ProjectAutoSetup.RepoAssetsItem).Outcome);
    }

    [Fact]
    public void Too_many_rule_bytes_need_a_person()
    {
        var result = Decide(null, [Rule("CLAUDE.md", ProjectAutoSetup.MaxRulesBytes + 1)], new() { ["CLAUDE.md"] = "x" });

        Assert.Equal(AutoSetupOutcomes.NeedsPerson, Of(result, ProjectAutoSetup.RepoAssetsItem).Outcome);
    }

    [Fact]
    public void A_person_answer_about_the_files_is_kept_even_when_it_was_none()
    {
        var result = Decide(null, [Rule("CLAUDE.md")], new() { ["CLAUDE.md"] = "x" }, chosen: true);

        Assert.Equal(RepoAssets.None, result.Config.RepoAssets);
        Assert.Equal(AutoSetupOutcomes.Kept, Of(result, ProjectAutoSetup.RepoAssetsItem).Outcome);
    }

    [Fact]
    public void Untracked_copies_of_rule_files_are_left_out_when_git_lists_the_files()
    {
        var history = History(["#1 a"], files: ["CLAUDE.md"]);
        var result = Decide(history, [Rule("CLAUDE.md"), Rule(".claude/worktrees/x/CLAUDE.md")], new() { ["CLAUDE.md"] = "x", [".claude/worktrees/x/CLAUDE.md"] = "ghp_abcdefghijklmnopqrstuvwxyz0123456789" });

        Assert.Equal(RepoAssets.Rules, result.Config.RepoAssets);
    }

    [Fact]
    public void The_repository_own_code_style_rule_settles_the_style_item_once_rules_are_on()
    {
        var result = Decide(null, [Rule("CLAUDE.md"), Rule(".claude/rules/code-style.md")], new() { ["CLAUDE.md"] = "x", [".claude/rules/code-style.md"] = "Use var." });

        var d = Of(result, ProjectAutoSetup.StyleRuleItem);
        Assert.Equal(AutoSetupOutcomes.Kept, d.Outcome);
        Assert.Contains(".claude/rules/code-style.md", d.Summary);
    }

    [Fact]
    public void No_style_decision_while_the_rules_stay_off()
    {
        var result = Decide(null, [Rule(".claude/rules/code-style.md")], new() { [".claude/rules/code-style.md"] = "ghp_abcdefghijklmnopqrstuvwxyz0123456789" });

        Assert.DoesNotContain(result.Decisions, d => d.Item == ProjectAutoSetup.StyleRuleItem);
    }

    [Fact]
    public void The_identity_is_taken_from_the_repository_git_author_and_shown()
    {
        var result = Decide(null, author: new Autopilot.Core.Git.GitIdentity("Pat Dev", "pat@example.com"));

        var d = Of(result, ProjectAutoSetup.IdentityItem);
        Assert.Equal(AutoSetupOutcomes.Applied, d.Outcome);
        Assert.Equal("Pat Dev <pat@example.com>", d.Summary);
        Assert.Equal("Pat Dev", result.Config.Identity!.Name);
        Assert.Equal("pat@example.com", result.Config.Identity.Email);
        Assert.Null(result.Previous.Identity);
        Assert.Null(result.Previous.RestoreInto(result.Config).Identity);
    }

    [Fact]
    public void A_set_identity_is_kept_and_no_git_author_asks_a_person()
    {
        var set = new AutopilotConfig { Identity = new IdentityConfig { Name = "Bot", Email = "bot@example.com" } };
        var kept = Decide(null, config: set, author: new Autopilot.Core.Git.GitIdentity("Pat Dev", "pat@example.com"));
        Assert.Equal(AutoSetupOutcomes.Kept, Of(kept, ProjectAutoSetup.IdentityItem).Outcome);
        Assert.Equal("Bot", kept.Config.Identity!.Name);

        var none = Decide(null);
        Assert.Equal(AutoSetupOutcomes.NeedsPerson, Of(none, ProjectAutoSetup.IdentityItem).Outcome);
        Assert.Null(none.Config.Identity);
    }
}
