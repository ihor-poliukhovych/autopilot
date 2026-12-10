using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests;

/// <summary>Task 976: <c>branchTemplate</c> names task branches when {id} is its only placeholder; otherwise the prefix does.</summary>
public sealed class TaskBranchNameTests
{
    private static AutopilotConfig Config(string? template, string prefix = "autopilot/") =>
        new() { BranchTemplate = template, BranchPrefix = prefix };

    [Fact]
    public void With_no_template_the_branch_is_prefix_and_id()
    {
        Assert.Equal("autopilot/42", NamingTemplates.TaskBranch(Config(null), "42"));
        Assert.Equal("work/42", NamingTemplates.TaskBranch(Config("  ", "work/"), "42"));
    }

    [Theory]
    [InlineData("feat/{id}", "feat/42", "feat/")]
    [InlineData("task/task-{id}", "task/task-42", "task/task-")]
    [InlineData("feat/{id}-x", "feat/42-x", "feat/")]
    public void A_template_with_only_id_is_applied(string template, string expected, string prefix)
    {
        Assert.Equal(expected, NamingTemplates.TaskBranch(Config(template), "42"));
        Assert.Equal(prefix, NamingTemplates.TaskBranchPrefix(Config(template)));
        Assert.Null(NamingTemplates.BranchTemplateNotAppliedReason(Config(template)));
    }

    [Theory]
    [InlineData("feat/{id}-{slug}")]
    [InlineData("{type}/{id}")]
    [InlineData("feat/{id}-{title}")]
    [InlineData("{id}")]
    [InlineData("feat/{id}/{id}")]
    [InlineData("feat/{id")]
    public void Any_other_template_falls_back_to_the_prefix_and_says_why(string template)
    {
        var config = Config(template);

        Assert.Equal("autopilot/42", NamingTemplates.TaskBranch(config, "42"));
        Assert.Equal("autopilot/", NamingTemplates.TaskBranchPrefix(config));
        var reason = NamingTemplates.BranchTemplateNotAppliedReason(config);
        Assert.NotNull(reason);
        Assert.Contains("is not applied", reason, StringComparison.Ordinal);
        Assert.Contains("sole placeholder is {id}", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Old_names_are_still_candidates_after_the_template_is_set()
    {
        var names = NamingTemplates.TaskBranchNames(Config("feat/{id}", "work/"), "42");

        Assert.Equal(["feat/42", "work/42", "autopilot/42"], names);
    }

    [Fact]
    public async Task An_existing_branch_with_the_old_prefix_is_found_and_a_new_task_gets_the_template_name()
    {
        var config = Config("feat/{id}");
        var existing = new HashSet<string> { "autopilot/7" };
        Task<bool> Exists(string name, CancellationToken _) => Task.FromResult(existing.Contains(name));

        Assert.Equal("autopilot/7", await NamingTemplates.ExistingTaskBranchAsync(config, "7", Exists, default));
        Assert.Equal("feat/8", await NamingTemplates.ExistingTaskBranchAsync(config, "8", Exists, default));
        existing.Add("feat/7");
        Assert.Equal("feat/7", await NamingTemplates.ExistingTaskBranchAsync(config, "7", Exists, default));
    }

    [Fact]
    public void The_build_branch_step_uses_the_template()
    {
        Assert.Equal("autopilot/a-b-c", Autopilot.Core.Runs.BuildBranchStep.BranchNameFor("a b/c"));
        Assert.Equal("feat/a-b-c", Autopilot.Core.Runs.BuildBranchStep.BranchNameFor("a b/c", Config("feat/{id}")));
    }
}
