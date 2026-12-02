using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests;

/// <summary>Why an Inbox item the pool master answered is still there: count, last answer, why, what a person does.</summary>
public sealed class MasterAnswerDiagnosisTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);

    private static PoolDecision Answer(long id, string task, string answer, int hours, DateTimeOffset? reverted = null, string question = "Q?") =>
        new(id, task, DecisionKinds.Answer, question, answer, "why", "other", At.AddHours(hours), reverted);

    [Fact]
    public void A_task_the_master_never_answered_has_no_diagnosis()
    {
        var failure = new PoolDecision(1, "590", DecisionKinds.Failure, "Failed.", "Task", "why", null, At, null);

        Assert.Null(MasterAnswerDiagnoses.For("590", [failure, Answer(2, "22", "Keep it.", 0)], "Retries are used up.", null));
    }

    [Fact]
    public void Counts_the_answers_of_this_task_and_names_the_newest_without_undone_ones_and_card_endings()
    {
        var decisions = new[]
        {
            Answer(1, "22", "First.", 0),
            Answer(2, "22", "Undone.", 1, reverted: At.AddHours(2)),
            Answer(3, "22", "Close (not needed)", 3, question: ParkedEndings.EndingQuestion),
            Answer(4, "18", "Other task.", 4),
            Answer(5, "22", "Latest.", 2),
        };
        var park = "The task is still not ready after the master's answer. Triage says needs-human: A person already decided. Should it stay parked? I recommend yes.";

        var d = MasterAnswerDiagnoses.For("22", decisions, park, null)!;

        Assert.Equal(2, d.Answers);
        Assert.Equal("Latest.", d.LastAnswer);
        Assert.Equal(At.AddHours(2), d.LastAnswerAt);
        Assert.False(d.Stopped);
        Assert.Equal("After the answer triage still says needs-human: A person already decided.", d.Why);
        Assert.Equal("Decide: Should it stay parked? Then answer it, close the task, or take it yourself.", d.PersonMust);
    }

    [Fact]
    public void A_park_of_the_stopped_master_is_marked_stopped_and_read_through_what_the_recheck_put_ahead()
    {
        var park = ParkTexts.Stays("Still here.", ParkTexts.MasterStopped(2, "needs-human", "The paths still contain {P}. Which folder owns it?"));

        var d = MasterAnswerDiagnoses.For("473", [Answer(1, "473", "Hold it.", 0), Answer(2, "473", "Hold it again.", 1)], park, null)!;

        Assert.True(d.Stopped);
        Assert.Equal("After the answer triage still says needs-human: The paths still contain {P}.", d.Why);
        Assert.Equal("Decide: Which folder owns it? Then answer it, close the task, or take it yourself.", d.PersonMust);
        Assert.Contains("The master answered 2 times and stopped. Last answer (", MasterAnswerDiagnoses.Line(d, TimeZoneInfo.Utc), StringComparison.Ordinal);
    }

    [Fact]
    public void A_question_asked_again_without_a_park_and_without_a_question_mark_still_says_what_to_do()
    {
        var d = MasterAnswerDiagnoses.For("18", [Answer(1, "18", "Run the pilot by hand.", 0)], null, "The pilot is done by hand. Nothing for an agent.")!;

        Assert.Equal(1, d.Answers);
        Assert.Equal("Triage asked again after the master's answer: The pilot is done by hand.", d.Why);
        Assert.StartsWith("Answer the question, close the task, or take it yourself", d.PersonMust, StringComparison.Ordinal);
        Assert.Contains("answered once.", MasterAnswerDiagnoses.Line(d, TimeZoneInfo.Utc), StringComparison.Ordinal);
    }
}
