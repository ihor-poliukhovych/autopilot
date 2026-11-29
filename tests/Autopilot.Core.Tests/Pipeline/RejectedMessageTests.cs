using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>The pool master reads the rejection message to write notes for the next attempt, so it names what was wrong.</summary>
public sealed class RejectedMessageTests
{
    [Fact]
    public void The_message_lists_each_finding_and_what_the_reviewer_asked_for()
    {
        var decision = new GateDecision(GateOutcome.Rejected,
        [
            new GateFinding("tests.pass", "Tests failed on a clean checkout of the branch."),
            new GateFinding("evidence.review", "The reviewer said RequestChanges, not Approve."),
        ]);

        var message = AutopilotPipeline.RejectedMessage(decision, ["Remove the temporary repeat test.", "Fix the race in the fake runner."]);

        Assert.StartsWith("The merge gate rejected the change (2 finding(s)):", message, StringComparison.Ordinal);
        Assert.Contains("- [tests.pass] Tests failed on a clean checkout of the branch.", message, StringComparison.Ordinal);
        Assert.Contains("- [evidence.review] The reviewer said RequestChanges, not Approve.", message, StringComparison.Ordinal);
        Assert.Contains("The reviewer asked for:\n- Remove the temporary repeat test.\n- Fix the race in the fake runner.", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Reviewer_findings_are_left_out_when_the_reviewer_approved()
    {
        var decision = new GateDecision(GateOutcome.Rejected, [new GateFinding("scope.files", "8 files changed outside tests; the limit is 6.")]);

        var message = AutopilotPipeline.RejectedMessage(decision, ["A minor note."]);

        Assert.Contains("[scope.files]", message, StringComparison.Ordinal);
        Assert.DoesNotContain("reviewer asked", message, StringComparison.Ordinal);
    }
}
