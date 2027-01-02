using Autopilot.Core.Git;
using Autopilot.Core.Pool;

namespace Autopilot.Cli.Tests;

public sealed class RunLeftoversTests
{
    [Fact]
    public async Task A_branch_with_nothing_new_and_its_worktree_are_removed()
    {
        using var repo = await TestRepo.CreateAsync();
        var worktree = Path.Combine(repo.WorktreeRoot, "7");
        await repo.Git.AddWorktreeAsync(worktree, "autopilot/7", "main"); // a run that died right after it started

        var said = await new RunLeftovers(repo.Git, "autopilot/", () => ["main"]).ReleaseAsync("7", default);

        Assert.Contains("Removed the branch autopilot/7", said, StringComparison.Ordinal);
        Assert.False(await repo.Git.BranchExistsAsync("autopilot/7"));
        Assert.False(Directory.Exists(worktree));
        await repo.Git.AddWorktreeAsync(worktree, "autopilot/7", "main"); // the next run can start
    }

    [Fact]
    public async Task A_branch_with_work_is_kept_under_a_new_name_and_the_name_is_free_again()
    {
        using var repo = await TestRepo.CreateAsync();
        var worktree = Path.Combine(repo.WorktreeRoot, "7");
        await repo.Git.AddWorktreeAsync(worktree, "autopilot/7", "main");
        File.WriteAllText(Path.Combine(worktree, "work.txt"), "half done\n");
        await repo.Git.CommitAllAsync(worktree, "7: half done");

        var said = await new RunLeftovers(repo.Git, "autopilot/", () => ["main"]).ReleaseAsync("7", default);

        Assert.Contains("autopilot/7-attempt-1", said, StringComparison.Ordinal);
        Assert.False(await repo.Git.BranchExistsAsync("autopilot/7"));
        Assert.True(await repo.Git.BranchExistsAsync("autopilot/7-attempt-1"));
        Assert.False(Directory.Exists(worktree));

        // A second dead run on the same task does not overwrite the first one's work.
        await repo.Git.AddWorktreeAsync(worktree, "autopilot/7", "main");
        File.WriteAllText(Path.Combine(worktree, "other.txt"), "again\n");
        await repo.Git.CommitAllAsync(worktree, "7: again");
        await new RunLeftovers(repo.Git, "autopilot/", () => ["main"]).ReleaseAsync("7", default);
        Assert.True(await repo.Git.BranchExistsAsync("autopilot/7-attempt-2"));
    }

    [Fact]
    public async Task What_a_review_left_when_Autopilot_was_killed_is_named_in_the_sentence_for_the_log()
    {
        using var repo = await TestRepo.CreateAsync();
        var worktree = Path.Combine(repo.WorktreeRoot, "7");
        await repo.Git.AddWorktreeAsync(worktree, "autopilot/7", "main");
        File.WriteAllText(Path.Combine(worktree, "work.txt"), "half done\n");
        _ = await WorktreeSnapshot.TakeAsync(repo.Git, worktree); // no restore: the process was killed during the review
        File.WriteAllText(Path.Combine(worktree, "reviewer.txt"), "x\n");

        var said = await new RunLeftovers(repo.Git, "autopilot/", () => ["main"]).ReleaseAsync("7", default);

        Assert.StartsWith("Kept the branch autopilot/7 left over from an earlier run as autopilot/7-attempt-1", said, StringComparison.Ordinal);
        Assert.Contains("may have been left by the reviewer: reviewer.txt", said, StringComparison.Ordinal);
        Assert.DoesNotContain("work.txt", said, StringComparison.Ordinal);
        Assert.Contains("reviewer.txt", await repo.GitAsync("log", "-1", "--format=%B", "autopilot/7-attempt-1"), StringComparison.Ordinal);
    }

    // A branch git cannot rename: its reflog file is gone (the machine stopped while it was written).
    private static async Task<string> BranchWithWorkAndNoReflogAsync(TestRepo repo, string branch, string id)
    {
        var worktree = Path.Combine(repo.WorktreeRoot, id);
        await repo.Git.AddWorktreeAsync(worktree, branch, "main");
        File.WriteAllText(Path.Combine(worktree, "work.txt"), "half done\n");
        await repo.Git.CommitAllAsync(worktree, id + ": half done");
        await repo.Git.RemoveWorktreeAsync(worktree);
        var reflog = Path.Combine([repo.Root, ".git", "logs", "refs", "heads", .. branch.Split('/')]);
        Assert.True(File.Exists(reflog));
        File.Delete(reflog);
        return await repo.Git.GetCommitAsync(branch) ?? throw new InvalidOperationException("no commit");
    }

    [Fact]
    public async Task A_branch_without_a_reflog_is_kept_as_the_attempt_branch_at_the_same_commit()
    {
        using var repo = await TestRepo.CreateAsync();
        var head = await BranchWithWorkAndNoReflogAsync(repo, "autopilot/7", "7");

        var said = await new RunLeftovers(repo.Git, "autopilot/", () => ["main"]).ReleaseAsync("7", default);

        Assert.StartsWith("Kept the branch autopilot/7", said, StringComparison.Ordinal);
        Assert.False(await repo.Git.BranchExistsAsync("autopilot/7"));
        Assert.Equal(head, await repo.Git.GetCommitAsync("autopilot/7-attempt-1"));
    }

    [Fact]
    public async Task Keeping_a_branch_without_a_reflog_for_a_retry_works_and_the_next_attempt_can_start()
    {
        using var repo = await TestRepo.CreateAsync();
        var head = await BranchWithWorkAndNoReflogAsync(repo, "autopilot/8", "8");

        await repo.Git.KeepBranchAsync("autopilot/8", "autopilot/8-attempt-1");

        Assert.False(await repo.Git.BranchExistsAsync("autopilot/8"));
        Assert.Equal(head, await repo.Git.GetCommitAsync("autopilot/8-attempt-1"));
        // The run goes on: the new task branch and its worktree can be made.
        var worktree = Path.Combine(repo.WorktreeRoot, "8-next");
        await repo.Git.AddWorktreeAsync(worktree, "autopilot/8", "main");
        Assert.True(Directory.Exists(worktree));
        Assert.True(await repo.Git.BranchExistsAsync("autopilot/8-attempt-1"));
    }

    [Fact]
    public async Task A_failure_to_keep_the_branch_names_the_branch_and_the_git_error()
    {
        using var repo = await TestRepo.CreateAsync();
        await BranchWithWorkAndNoReflogAsync(repo, "autopilot/9", "9");

        // The target name is taken by a branch git cannot replace: git branch fails.
        var ex = await Assert.ThrowsAsync<BranchKeepException>(() => repo.Git.KeepBranchAsync("autopilot/9", "main"));

        Assert.Contains("autopilot/9", ex.Message, StringComparison.Ordinal);
        Assert.Contains("already exists", ex.Message, StringComparison.Ordinal);
        Assert.True(await repo.Git.BranchExistsAsync("autopilot/9"));
    }

    [Fact]
    public async Task Nothing_left_over_means_nothing_to_do()
    {
        using var repo = await TestRepo.CreateAsync();

        Assert.Null(await new RunLeftovers(repo.Git, "autopilot/", () => ["main"]).ReleaseAsync("7", default));
    }
    [Fact]
    public async Task With_a_template_that_has_only_id_the_template_branch_is_released_and_an_old_prefix_branch_still_is()
    {
        using var repo = await TestRepo.CreateAsync();
        var config = new Autopilot.Core.Config.AutopilotConfig { BranchTemplate = "feat/{id}" };
        await repo.Git.AddWorktreeAsync(Path.Combine(repo.WorktreeRoot, "7"), "feat/7", "main");
        await repo.Git.AddWorktreeAsync(Path.Combine(repo.WorktreeRoot, "8"), "autopilot/8", "main");

        var leftovers = new RunLeftovers(repo.Git, config, () => ["main"]);
        Assert.Contains("Removed the branch feat/7", await leftovers.ReleaseAsync("7", default), StringComparison.Ordinal);
        Assert.Contains("Removed the branch autopilot/8", await leftovers.ReleaseAsync("8", default), StringComparison.Ordinal);
        Assert.False(await repo.Git.BranchExistsAsync("feat/7"));
    }
}
