using Autopilot.Cli.Commands;
using Autopilot.Core.Intake;
using Autopilot.Core.Process;

namespace Autopilot.Cli.Tests;

/// <summary>The doctor line about a required review on the GitHub base branch, with a fake gh.</summary>
public sealed class DoctorGitHubBaseReviewTests
{
    private const string Remote = "https://github.com/acme/widgets.git";

    private static ProcessResult Ok(string json) => new(0, json, string.Empty, json, false, TimeSpan.Zero);

    private static ProcessResult Failed(string error) => new(1, string.Empty, error, error, false, TimeSpan.Zero);

    private static (GhCliBranchRulesReader Reader, List<string[]> Calls) Gh(string rules, ProcessResult? classic = null)
    {
        var calls = new List<string[]>();
        var reader = new GhCliBranchRulesReader((args, _) =>
        {
            calls.Add([.. args]);
            return Task.FromResult(args[1].EndsWith("/protection", StringComparison.Ordinal) ? classic ?? Failed("HTTP 404: Branch not protected") : Ok(rules));
        });
        return (reader, calls);
    }

    private static Task<CheckResult?> CheckAsync(GhCliBranchRulesReader reader, string? remote = Remote) =>
        DoctorCommand.GitHubBaseReviewCheckAsync(remote, "main", reader, CancellationToken.None);

    [Fact]
    public async Task A_ruleset_with_one_approval_is_ok_and_gh_only_reads()
    {
        var (reader, calls) = Gh("""[{"type":"pull_request","parameters":{"required_approving_review_count":1}}]""");
        var check = await CheckAsync(reader);
        Assert.Equal(CheckStatus.Ok, check!.Status);
        Assert.Contains(calls, c => c[1] == "repos/acme/widgets/rules/branches/main");
        Assert.All(calls, c =>
        {
            Assert.Equal("api", c[0]);
            Assert.DoesNotContain(c, a => a is "-X" or "--method" or "-f" or "-F" or "--field" or "--raw-field" or "--input");
        });
    }

    [Fact]
    public async Task No_rules_warn_and_name_the_branch_and_the_ruleset()
    {
        var check = await CheckAsync(Gh("[]").Reader);
        Assert.Equal(CheckStatus.Warn, check!.Status);
        Assert.Contains("main", check.Detail);
        Assert.Contains("Rulesets", check.Fix);
    }

    [Fact]
    public async Task Zero_required_approvals_count_as_no_review()
    {
        var check = await CheckAsync(Gh("""[{"type":"pull_request","parameters":{"required_approving_review_count":0}}]""").Reader);
        Assert.Equal(CheckStatus.Warn, check!.Status);
    }

    [Fact]
    public async Task Classic_protection_with_one_approval_is_ok()
    {
        var check = await CheckAsync(Gh("[]", Ok("""{"required_pull_request_reviews":{"required_approving_review_count":1}}""")).Reader);
        Assert.Equal(CheckStatus.Ok, check!.Status);
    }

    [Fact]
    public async Task A_gh_failure_is_skip_and_a_foreign_remote_leaves_the_line_out()
    {
        var broken = new GhCliBranchRulesReader((_, _) => Task.FromResult(Failed("gh: not logged in")));
        var check = await CheckAsync(broken);
        Assert.Equal(CheckStatus.Skip, check!.Status);
        Assert.Contains("not logged in", check.Detail);
        Assert.Null(await CheckAsync(broken, "https://example.com/acme/widgets.git"));
    }
}
