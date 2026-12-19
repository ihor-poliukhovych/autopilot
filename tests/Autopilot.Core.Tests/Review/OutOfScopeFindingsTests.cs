using Autopilot.Core;
using Autopilot.Core.Prompts;
using Autopilot.Core.Review;
using Xunit;

namespace Autopilot.Core.Tests.Review;

/// <summary>A reviewer finding the fix round cannot act on (outside the writable and task paths) becomes a note, unless it is about security or a protected path.</summary>
public sealed class OutOfScopeFindingsTests
{
    private static readonly string[] Writable = ["src/**", "tests/**"];
    private static readonly string[] Protected = [".github/workflows/**"];

    private static string Finding(string file, string text, string? ruleId = null) =>
        ReviewFindingFilter.Format(new ReviewFinding(FindingSeverity.Major, file, 3, text, ruleId is null ? "A reader follows the old steps." : null, ruleId, "Update it."));

    [Fact]
    public void A_readme_finding_outside_the_writable_paths_becomes_a_note()
    {
        var finding = Finding("README.md", "The README still describes the old flag.");
        var review = new ReviewResult(ReviewVerdict.RequestChanges, [finding]);

        var result = OutOfScopeFindings.Apply(review, Writable, null, Protected);

        Assert.Empty(result.Findings);
        Assert.Equal(ReviewVerdict.Approve, result.Verdict);
        Assert.Contains(OutOfScopeFindings.NotePrefix + finding, result.Notes!);
    }

    [Fact]
    public void A_security_finding_outside_the_writable_paths_still_blocks()
    {
        var finding = Finding("deploy/settings.json", "The change writes a secret token into the deploy settings.", ruleId: "no-secrets");
        var review = new ReviewResult(ReviewVerdict.RequestChanges, [finding]);

        var result = OutOfScopeFindings.Apply(review, Writable, null, Protected);

        Assert.Equal([finding], result.Findings);
        Assert.Equal(ReviewVerdict.RequestChanges, result.Verdict);
    }

    [Fact]
    public void A_finding_inside_src_still_blocks()
    {
        var inside = Finding("src/Calc.cs", "Add returns the wrong sum.");
        var outside = Finding("docs/guide.md", "The guide names the old command.");
        var review = new ReviewResult(ReviewVerdict.RequestChanges, [inside, outside]);

        var result = OutOfScopeFindings.Apply(review, Writable, null, Protected);

        Assert.Equal([inside], result.Findings);
        Assert.Equal(ReviewVerdict.RequestChanges, result.Verdict);
        Assert.Contains(OutOfScopeFindings.NotePrefix + outside, result.Notes!);
    }

    [Fact]
    public void A_finding_on_a_protected_path_or_a_task_path_still_blocks()
    {
        var workflow = Finding(".github/workflows/ci.yml", "The workflow skips the test step.");
        var taskDoc = "Still open from an earlier round: " + Finding("docs/AUDIT.md", "The audit misses the new step.");
        var review = new ReviewResult(ReviewVerdict.RequestChanges, [workflow, taskDoc]);

        var result = OutOfScopeFindings.Apply(review, Writable, ["docs/AUDIT.md"], Protected);

        Assert.Same(review, result);
    }

    [Fact]
    public void A_finding_on_a_blocked_path_goes_to_a_person_but_a_security_finding_still_blocks()
    {
        string[] blocked = ["**/Migrations/**"];
        var migration = Finding("src/Data/Migrations/001_Add.cs", "The additive migration is missing.");
        var security = Finding("src/Data/Migrations/002_Keys.cs", "The migration writes a secret token into the table.", ruleId: "no-secrets");

        var only = OutOfScopeFindings.ApplyBlocked(new ReviewResult(ReviewVerdict.RequestChanges, [migration]), blocked);
        var mixed = OutOfScopeFindings.ApplyBlocked(new ReviewResult(ReviewVerdict.RequestChanges, [migration, security]), blocked);

        Assert.Equal(ReviewVerdict.Approve, only.Verdict);
        Assert.Equal([migration], OutOfScopeFindings.ForPerson(only));
        Assert.Equal([security], mixed.Findings);
        Assert.Equal(ReviewVerdict.RequestChanges, mixed.Verdict);
        Assert.Empty(OutOfScopeFindings.ForPerson(mixed));
    }

    [Fact]
    public void The_reviewer_and_triage_prompts_list_the_writable_paths()
    {
        var item = new WorkItem("1", "Add", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["Add returns 5"], RiskLevel.Low);

        var reviewer = PromptLibrary.ReviewerPrompt(item, triage, "diff", writablePaths: ["src/**"]);
        var triagePrompt = PromptLibrary.TriagePrompt(item, writablePaths: ["src/**"]);

        Assert.Contains("## Writable paths", reviewer, StringComparison.Ordinal);
        Assert.Contains("- `src/**`", reviewer, StringComparison.Ordinal);
        Assert.Contains("## Writable paths", triagePrompt, StringComparison.Ordinal);
        Assert.Contains("- `src/**`", triagePrompt, StringComparison.Ordinal);
    }
}
