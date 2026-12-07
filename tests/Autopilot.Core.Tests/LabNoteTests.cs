using Autopilot.Core.Evals;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tests;

public sealed class LabNoteTests
{
    private static string Diff(params string[] paths) =>
        string.Join('\n', paths.Select(p => $"diff --git a/{p} b/{p}\n--- a/{p}\n+++ b/{p}\n@@ -1 +1 @@\n-a\n+b"));

    [Theory]
    [InlineData("src/Autopilot.Core/Prompts/triage.md", true)]
    [InlineData("prompts/system.md", true)]
    [InlineData(".claude/rules/x.md", true)]
    [InlineData("docs/autonomy.md", true)]
    [InlineData("docs/decisions/a.md", true)]
    [InlineData("src/Autopilot.Core/Evals/EvalRunner.cs", false)]
    [InlineData("docs/EVALS.md", false)]
    [InlineData("README.md", false)]
    public void Only_files_that_steer_the_agent_count(string path, bool expected)
    {
        Assert.Equal(expected, LabNote.IsAgentBehaviour(path));
    }

    [Fact]
    public void A_change_to_a_prompt_gets_a_lab_line_with_the_path()
    {
        var line = LabNote.Line(Diff("src/Autopilot.Core/Prompts/triage.md", "src/A.cs"));

        Assert.NotNull(line);
        Assert.StartsWith("Lab: not run.", line);
        Assert.Contains("`src/Autopilot.Core/Prompts/triage.md`", line);
        Assert.DoesNotContain("src/A.cs", line);
    }

    [Fact]
    public void A_code_only_change_gets_no_lab_line()
    {
        Assert.Null(LabNote.Line(Diff("src/A.cs", "tests/ATests.cs")));
        Assert.Null(LabNote.Line(null));
    }

    [Fact]
    public void Many_files_are_cut_to_five_and_a_count()
    {
        var line = LabNote.Line(Diff(Enumerable.Range(1, 8).Select(i => $".claude/r{i}.md").ToArray()));

        Assert.Contains("and 3 more", line);
    }

    [Fact]
    public void The_description_has_a_lab_section_only_for_such_changes()
    {
        var evidence = new Evidence("1", null, new SelfReview("Done.", ["T"], []), new ReviewResult(ReviewVerdict.Approve, []));
        PublishRequest Request(string diff) => new(new WorkItem("1", "task", "body", []), "autopilot/1", diff, new GateDecision(GateOutcome.Passed, []), evidence);

        Assert.Contains("## Lab", LocalPublisher.PullRequestText(Request(Diff("prompts/a.md"))));
        Assert.DoesNotContain("## Lab", LocalPublisher.PullRequestText(Request(Diff("src/A.cs"))));
    }
}
