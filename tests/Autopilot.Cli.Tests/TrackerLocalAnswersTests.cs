using Autopilot.Cli;
using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>Issue 487: a comment written in Autopilot on a tracker item is read by triage, and the person is told where it goes.</summary>
public sealed class TrackerLocalAnswersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-local-answers-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); } }

    private LocalTaskService Tasks() => new(new Workspace(_root), "demo");

    [Fact]
    public void Local_comments_on_a_tracker_copy_reach_triage_but_not_the_ones_already_sent_or_written_by_autopilot()
    {
        var tasks = Tasks();
        var copy = tasks.Import(new TaskImport("4321", "Sign out", "Add a button", [], false)).Task;
        tasks.Comment(copy.Number, "Use the existing header menu.", "ihor");
        tasks.Comment(copy.Number, "triaged: needs a person", "autopilot");

        var answers = ProjectServices.LocalAnswersOf(tasks, "4321");

        Assert.Equal(["Use the existing header menu."], answers);
        Assert.Empty(ProjectServices.LocalAnswersOf(tasks, "9999"));
    }

    [Fact]
    public async Task A_tracker_copy_with_a_needs_human_triage_and_an_answer_comment_gives_an_answered_question_with_its_note()
    {
        var tasks = Tasks();
        var copy = tasks.Import(new TaskImport("4321", "Sign out", "Add a button", [], false)).Task;
        var store = new TriageStore(_root);
        var item = new WorkItem("4321", "Sign out", "Add a button", []);
        Assert.Empty(ProjectServices.TrackerEarlierQuestionsOf(tasks, store, "4321"));

        await store.SaveAsync(item, new TriageResult(TriageLabel.NeedsHuman, "Left out, or kept with a name?", [], RiskLevel.Low, Options: ["Left out", "Kept"]), CancellationToken.None);
        Assert.Empty(ProjectServices.TrackerEarlierQuestionsOf(tasks, store, "4321"));
        TriageAnswer.Record(tasks, copy.Number, TriageAnswer.Compose(["Left out", "Kept"], 2, "Keep it as Footer."), "ihor", trackerCopy: true);

        var question = Assert.Single(ProjectServices.TrackerEarlierQuestionsOf(tasks, store, "4321"));
        Assert.Equal("Left out, or kept with a name?", question.Question);
        Assert.Contains("Keep it as Footer.", question.Answer, StringComparison.Ordinal);
        Assert.NotNull(EarlierAnswers.Match("Another wording?", ["Kept"], [question]));

        var prompt = PromptLibrary.TriagePrompt(item, earlierAnswers: [question]);
        Assert.Contains("## Questions already answered on this task", prompt, StringComparison.Ordinal);
        Assert.Contains("Keep it as Footer.", prompt, StringComparison.Ordinal);

        // A different question stored after that answer, with other options, is not the answered one.
        await store.SaveAsync(item, new TriageResult(TriageLabel.NeedsHuman, "Which colour?", [], RiskLevel.Low, Options: ["Red", "Blue"]), CancellationToken.None);
        Assert.Empty(ProjectServices.TrackerEarlierQuestionsOf(tasks, store, "4321"));
    }

    [Fact]
    public void The_triage_prompt_marks_local_answers_and_leaves_them_out_when_there_are_none()
    {
        var item = new WorkItem("4321", "Sign out", "Add a button", []);

        var with = PromptLibrary.TriagePrompt(item, localAnswers: ["Use the existing header menu."]);
        var without = PromptLibrary.TriagePrompt(item);

        Assert.Contains(PromptLibrary.LocalAnswersHeading, with, StringComparison.Ordinal);
        Assert.Contains("- Use the existing header menu.", with, StringComparison.Ordinal);
        Assert.DoesNotContain(PromptLibrary.LocalAnswersHeading, without, StringComparison.Ordinal);
    }

    [Fact]
    public void The_comment_note_says_the_tracker_does_not_get_it_and_names_the_command_for_an_azure_devops_id()
    {
        var ado = TaskCommand.TrackerNote("4321");
        Assert.Contains("not posted to the tracker", ado, StringComparison.Ordinal);
        Assert.Contains("autopilot ado workitem comment 4321", ado, StringComparison.Ordinal);
        Assert.DoesNotContain("autopilot ado", TaskCommand.TrackerNote("github:owner/repo#7"), StringComparison.Ordinal);
    }
}
