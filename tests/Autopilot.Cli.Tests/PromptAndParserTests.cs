using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Prompts;

namespace Autopilot.Cli.Tests;

public sealed class PromptAndParserTests
{
    private static AgentRunResult Text(string text) =>
        new(true, text, null, 1, TokenUsage.Zero, TimeSpan.Zero, null, null);

    [Theory]
    [InlineData(AgentRole.Triage, "needs-human")]
    [InlineData(AgentRole.Implementer, "never touch")]
    [InlineData(AgentRole.Reviewer, "request-changes")]
    public void System_prompts_and_schemas_are_embedded(AgentRole role, string expected)
    {
        Assert.Contains(expected, PromptLibrary.SystemPrompt(role), StringComparison.OrdinalIgnoreCase);
        using var schema = JsonDocument.Parse(PromptLibrary.OutputSchema(role));
        Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public void Triage_treats_a_step_only_a_person_can_do_after_the_merge_as_a_post_merge_item()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Triage);
        Assert.Contains("After the merge, a person", prompt, StringComparison.Ordinal);
        Assert.Contains("do not ask again a question that the text already answers", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Triage_gets_the_size_limits_of_one_round_and_plans_slices_only_past_them()
    {
        // Task 768 ran as 3 slices and then 4, though one round was allowed 40 files: slices cost time, not the size of the PR.
        var item = new WorkItem("1", "Panel bar", "Replace the action rows.", []);

        var prompt = PromptLibrary.TriagePrompt(item, gate: new GateConfig { MaxFilesChanged = 40, MaxSourceLinesChanged = 4000 });

        Assert.Contains("One round may change up to 40 files and 4000 lines outside tests", prompt, StringComparison.Ordinal);
        Assert.Contains("Leave `slices` empty when the change fits these limits", prompt, StringComparison.Ordinal);
        Assert.Contains("Prefer one round", PromptLibrary.SystemPrompt(AgentRole.Triage), StringComparison.Ordinal);
        Assert.DoesNotContain("Size limits of one round", PromptLibrary.TriagePrompt(item), StringComparison.Ordinal);
    }

    [Fact]
    public void Triage_lists_the_commands_the_implementer_may_run_and_asks_about_a_missing_program()
    {
        // Issue 710: a task that needs yt-dlp was agent-ready and failed only after the run.
        var item = new WorkItem("1", "Subtitles", "Download them with `yt-dlp ...`.", []);

        var prompt = PromptLibrary.TriagePrompt(item, allowedCommands: ["dotnet build", "git diff"]);

        Assert.Contains(PromptLibrary.AllowedCommandsHeading, prompt, StringComparison.Ordinal);
        Assert.Contains("- `dotnet build`", prompt, StringComparison.Ordinal);
        Assert.Contains("- `git diff`", prompt, StringComparison.Ordinal);
        Assert.Contains("matches none of these commands, answer `needs-human`", prompt, StringComparison.Ordinal);
        Assert.Contains("allow the program in the project settings", prompt, StringComparison.Ordinal);
        Assert.Contains("rewrite the task", prompt, StringComparison.Ordinal);
        Assert.Contains("only mentions, or gives as an example, does not count", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(PromptLibrary.AllowedCommandsHeading, PromptLibrary.TriagePrompt(item), StringComparison.Ordinal);
        Assert.DoesNotContain(PromptLibrary.AllowedCommandsHeading, PromptLibrary.TriagePrompt(item, allowedCommands: []), StringComparison.Ordinal);
    }

    [Fact]
    public void An_answered_security_task_gets_the_open_point_rule_and_a_task_without_an_answer_does_not()
    {
        // Issue 1013: a security task with a person's answer got a new question at every triage.
        var security = new WorkItem("1", "Token check", "Change the sign-in token check.", []);
        var answered = new[] { new Autopilot.Core.Tasks.TaskQuestion("Which scope?", DateTimeOffset.UnixEpoch, "Only the login page.", DateTimeOffset.UnixEpoch.AddHours(1)) };

        var prompt = PromptLibrary.TriagePrompt(security, earlierAnswers: answered);

        Assert.Contains(PromptLibrary.AnsweredSecurityRule, prompt, StringComparison.Ordinal);
        Assert.Contains("ask only about that point", prompt, StringComparison.Ordinal);
        Assert.Contains("the answer is the scope of the item", prompt, StringComparison.Ordinal);
        Assert.Contains("a person reviews the pull request", prompt, StringComparison.Ordinal);
        Assert.Contains("before the build", prompt, StringComparison.Ordinal);
        Assert.Contains("before the merge", prompt, StringComparison.Ordinal);
        Assert.Contains(PromptLibrary.AnsweredSecurityRule, PromptLibrary.TriagePrompt(security, localAnswers: [Autopilot.Core.Tasks.TriageAnswer.CommentBody("Only the login page.")]), StringComparison.Ordinal);

        // A comment that is no answer to a triage question does not make the prompt say that a person answered.
        Assert.DoesNotContain(PromptLibrary.AnsweredSecurityRule, PromptLibrary.TriagePrompt(security, localAnswers: ["Raise the priority of this one."]), StringComparison.Ordinal);

        // The label alone makes it a security task, as the pool master reads it.
        var labelled = new WorkItem("3", "Panel", "Move the button.", ["Security"]);
        Assert.Contains(PromptLibrary.AnsweredSecurityRule, PromptLibrary.TriagePrompt(labelled, earlierAnswers: answered), StringComparison.Ordinal);

        Assert.Contains("secrets, payments, personal data", PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal);
        Assert.Contains("a risk path or a protected path", PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal);
        Assert.Contains("takes precedence over the general sentence", PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal);
        Assert.Contains("only for what the answer settled", PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal);
        Assert.Contains("An answer that does not cover the question leads to a question", PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal);

        // No answer, or a task that is not about security: the prompt is unchanged.
        Assert.DoesNotContain("A security task that a person has answered", PromptLibrary.TriagePrompt(security), StringComparison.Ordinal);
        Assert.DoesNotContain("A security task that a person has answered", PromptLibrary.TriagePrompt(security, earlierAnswers: [answered[0] with { Answer = null, AnsweredAt = null }]), StringComparison.Ordinal);
        Assert.DoesNotContain("A security task that a person has answered", PromptLibrary.TriagePrompt(new WorkItem("2", "Panel", "Move the button.", []), earlierAnswers: answered), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answered_security_task_is_held_for_a_person_and_never_auto_merged()
    {
        var answered = new[] { new Autopilot.Core.Tasks.TaskQuestion("Which scope?", DateTimeOffset.UnixEpoch, "Only the login page.", DateTimeOffset.UnixEpoch.AddHours(1)) };
        var security = new WorkItem("1", "Token check", "Change the sign-in token check.", []);
        var hold = Autopilot.Core.Pipeline.NeedsPersonHold.AnsweredSecurity(security, () => true);
        Assert.NotNull(hold);
        Assert.Null(Autopilot.Core.Pipeline.NeedsPersonHold.AnsweredSecurity(security, () => false));
        Assert.Null(Autopilot.Core.Pipeline.NeedsPersonHold.AnsweredSecurity(new WorkItem("2", "Panel", "Move the button.", []), () => true));

        // The helper of the prompt rule: an answered question or a recorded answer, no other comment.
        Assert.True(Autopilot.Core.Tasks.PersonAnswers.HasRealAnswer(answered, []));
        Assert.True(Autopilot.Core.Tasks.PersonAnswers.HasRealAnswer([], [Autopilot.Core.Tasks.TriageAnswer.CommentBody("Yes.")]));
        Assert.False(Autopilot.Core.Tasks.PersonAnswers.HasRealAnswer([answered[0] with { Answer = null, AnsweredAt = null }], ["Raise the priority of this one."]));

        var folder = Path.Combine(Path.GetTempPath(), "autopilot-1280-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var passed = new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, []);
            var decision = await Autopilot.Core.Pipeline.NeedsPersonHold.WriteGateNotesAsync(_ => { }, "1", folder, null, passed, hold, CancellationToken.None);

            var warning = Assert.Single(decision.Warnings);
            Assert.Equal(Autopilot.Core.PullRequests.AutoMergeRules.AnsweredSecurityRule, warning.RuleId);
            Assert.Contains("gate hold:", await File.ReadAllTextAsync(Path.Combine(folder, "gate-log.txt")), StringComparison.Ordinal);

            var options = new Autopilot.Core.PullRequests.AutoMergeOptions(true, [], []);
            var low = new ChangeRating(ChangeRating.Low, "small");
            var why = Autopilot.Core.PullRequests.AutoMergeRules.WhyNotRated(options, "1", string.Empty, [], string.Empty, string.Empty, low, personHold: warning.Message);
            Assert.Contains("a person reviews the pull request", why, StringComparison.Ordinal);
            Assert.Contains("made agent-ready by a person's answer", Autopilot.Core.PullRequests.AutoMergeRules.WhyNot(options, "1", string.Empty, [], string.Empty, string.Empty, personHold: warning.Message), StringComparison.Ordinal);

            // Without the hold the result is the same as before.
            Assert.Null(Autopilot.Core.PullRequests.AutoMergeRules.WhyNotRated(options, "1", string.Empty, [], string.Empty, string.Empty, low));
            Assert.Null(Autopilot.Core.PullRequests.AutoMergeRules.WhyNot(options, "1", string.Empty, [], string.Empty, string.Empty));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Triage_follows_the_path_that_uses_a_thing_before_it_says_the_thing_does_not_exist()
    {
        // Issue 521: triage said a role-to-scope mapping did not exist; it is a lookup table read at run time.
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Triage);

        Assert.Contains("before you say that something does not exist", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("read at run time", prompt, StringComparison.Ordinal);
        Assert.Contains("what you searched", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_triage_prompt_asks_for_a_check_that_the_work_is_not_already_done_and_for_a_question_with_options()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Triage);

        Assert.Contains("already done", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Already done:", prompt, StringComparison.Ordinal);
        Assert.Contains("tests", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("recommend", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Implementer_prompt_lists_writable_paths_commands_and_findings()
    {
        var item = new WorkItem("001", "Fix", "Body text", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["returns 404"], RiskLevel.Low);

        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig(), ["Missing test for 404"]);

        Assert.Contains("`src/**`", prompt);
        Assert.Contains("dotnet build", prompt);
        Assert.Contains("- returns 404", prompt);
        Assert.Contains("- Missing test for 404", prompt);
        Assert.Contains(".autopilot/", prompt);
    }

    [Fact]
    public void A_persons_comments_since_the_last_implementer_run_reach_the_implementer_and_the_reviewer()
    {
        // Issue 943: a person sent a parked task back with a comment and neither agent followed it.
        var ran = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        var comments = new List<Autopilot.Core.Tasks.TaskComment>
        {
            new(1, 7, "ihor", "Old point, already handled.", ran.AddHours(-1), false),
            new(2, 7, "ihor", "Second point: rename the flag.", ran.AddHours(2), false),
            new(3, 7, "autopilot", "Autopilot's own words.", ran.AddHours(1), false),
            new(4, 7, "ihor", "Tracker text from outside.", ran.AddHours(1), true),
            new(5, 7, "ihor", "First point: keep the old test.", ran.AddHours(1), false),
            new(6, 7, Autopilot.Core.Tasks.PersonNotes.PoolMasterAuthor, "Master point.", ran.AddHours(3), false),
            new(8, 7, "ihor", Autopilot.Core.Tasks.PersonNotes.ApprovalPrefix + " (head abc):\n\n- t.cs: `1` -> `2`", ran.AddHours(4), false),
        };

        var notes = Autopilot.Core.Tasks.PersonNotes.After(comments, ran, "ihor");

        Assert.Equal(["First point: keep the old test.", "Second point: rename the flag.", "Master point."], notes);
        Assert.Equal(4, Autopilot.Core.Tasks.PersonNotes.After(comments, null, "ihor").Count);

        var item = new WorkItem("001", "Fix", "Body text", []) { PersonNotes = notes };
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["returns 404"], RiskLevel.Low);
        var implementer = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig(), ["Earlier finding"]);
        var reviewer = PromptLibrary.ReviewerPrompt(item, triage, "diff");

        foreach (var prompt in new[] { implementer, reviewer })
        {
            Assert.Contains(PromptLibrary.PersonNotesHeading, prompt, StringComparison.Ordinal);
            Assert.Contains("2. Second point: rename the flag.", prompt, StringComparison.Ordinal);
            Assert.True(prompt.IndexOf("First point", StringComparison.Ordinal) < prompt.IndexOf("Second point", StringComparison.Ordinal));
            Assert.DoesNotContain("Old point", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Tracker text", prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("Autopilot's own words", prompt, StringComparison.Ordinal);
        }

        Assert.True(implementer.IndexOf(PromptLibrary.PersonNotesHeading, StringComparison.Ordinal) < implementer.IndexOf("Earlier finding", StringComparison.Ordinal));
        Assert.Contains("blocking finding", reviewer, StringComparison.Ordinal);
        Assert.DoesNotContain(PromptLibrary.PersonNotesHeading, PromptLibrary.ImplementerPrompt(item with { PersonNotes = null }, triage, ["src/**"], new CommandsConfig()), StringComparison.Ordinal);
    }

    [Fact]
    public void Implementer_prompt_asks_for_proof_only_on_a_ui_task()
    {
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["shows it"], RiskLevel.Low);
        var ui = new WorkItem("001", "Redesign the banner", "Body", []) { ProofRequested = true };

        var asked = PromptLibrary.ImplementerPrompt(ui, triage, ["src/**"], new CommandsConfig());

        Assert.Contains("## Proof of the change", asked, StringComparison.Ordinal);
        Assert.Contains("proof.unavailable", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("Proof of the change", PromptLibrary.ImplementerPrompt(ui with { ProofRequested = false }, triage, ["src/**"], new CommandsConfig()), StringComparison.Ordinal);
    }

    [Fact]
    public void Self_review_reads_the_proof_and_ignores_an_empty_one()
    {
        Assert.True(OutputParser.TryParseSelfReview(Text("""
            {"summary": "s", "testsThatProveIt": [], "doubts": [],
             "proof": {"items": [{"label": " Banner ", "beforeImage": "C:/t/a.png", "afterImage": "C:/t/b.png"}, {"label": "empty"}, {"label": "Speed", "before": "12 s", "after": "4 s"}],
                       "unavailable": "no browser"}}
            """), out var self, out _));
        Assert.Equal(["Banner", "Speed"], self.Proof!.Items.Select(i => i.Label));
        Assert.Equal("C:/t/b.png", self.Proof.Items[0].AfterImage);
        Assert.Equal("4 s", self.Proof.Items[1].After);
        Assert.Equal("no browser", self.Proof.Unavailable);

        Assert.True(OutputParser.TryParseSelfReview(Text("""{"summary": "s", "testsThatProveIt": [], "doubts": [], "proof": {"items": []}}"""), out var none, out _));
        Assert.Null(none.Proof);
    }

    [Fact]
    public void Reviewer_prompt_holds_item_and_diff_only()
    {
        var item = new WorkItem("001", "Fix", "Body text", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "secret reason", ["returns 404"], RiskLevel.Low);

        var prompt = PromptLibrary.ReviewerPrompt(item, triage, "diff --git a/x b/x\n+new line\n");

        Assert.Contains("Body text", prompt);
        Assert.Contains("+new line", prompt);
        Assert.DoesNotContain("secret reason", prompt);
    }

    [Fact]
    public void Implementer_prompt_lists_the_acceptance_tests_before_the_triage_criteria()
    {
        var item = new WorkItem("001", "Fix", "Story text\n\n## Acceptance tests\n\n- given A, when B, then C\n- second test", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["returns 404"], RiskLevel.Low);

        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig());

        var at = prompt.IndexOf("## Acceptance tests", StringComparison.Ordinal);
        var criteria = prompt.IndexOf("## Acceptance criteria", StringComparison.Ordinal);
        Assert.True(at >= 0 && criteria > at);
        Assert.True(prompt.IndexOf("- given A, when B, then C", StringComparison.Ordinal) < prompt.IndexOf("- second test", StringComparison.Ordinal));
        Assert.Contains("Story text", prompt);
        Assert.Equal(1, prompt.Split("## Acceptance tests").Length - 1);
    }

    [Fact]
    public void Reviewer_prompt_lists_the_acceptance_tests_first_and_asks_to_check_each()
    {
        var item = new WorkItem("001", "Fix", "Story", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["returns 404"], RiskLevel.Low, AcceptanceTests: ["given A, then B"]);

        var prompt = PromptLibrary.ReviewerPrompt(item, triage, "diff");

        Assert.True(prompt.IndexOf("- given A, then B", StringComparison.Ordinal) < prompt.IndexOf("- returns 404", StringComparison.Ordinal));
        Assert.Contains("Check the diff against each acceptance test", prompt);
        var system = PromptLibrary.SystemPrompt(AgentRole.Reviewer);
        Assert.Contains("search the whole diff and the code it touches for other instances of the same mistake", system, StringComparison.Ordinal);
        Assert.Contains("leave out a place you only suspect", system, StringComparison.Ordinal);
    }

    [Fact]
    public void Prompts_without_acceptance_tests_have_no_such_section()
    {
        var item = new WorkItem("001", "Fix", "Body text", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["returns 404"], RiskLevel.Low);

        Assert.DoesNotContain("## Acceptance tests", PromptLibrary.ReviewerPrompt(item, triage, "diff"));
        Assert.DoesNotContain("## Acceptance tests", PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig()));
    }

    [Fact]
    public void Triage_reads_task_paths_and_drops_unsafe_ones()
    {
        var run = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "a" }, risk = "low", taskPaths = new[] { "`docs\\AUDIT.md`", "../x", " " } });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Equal(["docs/AUDIT.md"], triage.TaskPaths);
    }

    [Fact]
    public void Triage_proposes_the_numbers_of_acceptance_tests_to_remove_and_keeps_only_existing_ones()
    {
        var tests = new[] { "a", "b", "c" };
        var run = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "a" }, risk = "low", removeAcceptanceTests = new[] { 3, 2, 2, 0, 9 } });
        var none = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "a" }, risk = "low" });

        Assert.True(OutputParser.TryParseTriage(run, out var proposed, out _, tests));
        Assert.Equal([2, 3], proposed.RemoveAcceptanceTests);
        Assert.True(OutputParser.TryParseTriage(none, out var plain, out _, tests));
        Assert.Null(plain.RemoveAcceptanceTests);
    }

    [Fact]
    public void Triage_keeps_the_related_project_of_each_option_in_order()
    {
        var run = FakeAgentRunner.Answer(new
        {
            label = "needs-human",
            reason = "Needs a change in backend. Which way?",
            acceptanceCriteria = Array.Empty<string>(),
            risk = "low",
            options = new[] { "Add the field to OrderDto in backend", "Hide the field in the UI" },
            optionActions = new[] { "close-and-follow-up", "keep" },
            optionProjects = new[] { " backend ", "" },
        });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Equal(["backend", ""], triage.OptionProjects);
        Assert.Equal(["close-and-follow-up", "keep"], triage.OptionActions);
    }

    [Fact]
    public void Triage_without_a_related_project_has_no_option_projects()
    {
        var run = FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which?", acceptanceCriteria = Array.Empty<string>(), risk = "low", options = new[] { "A", "B" }, optionProjects = new[] { "", "" } });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Null(triage.OptionProjects);
    }

    [Fact]
    public void Triage_from_structured_output()
    {
        var run = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "a", " " }, risk = "medium" });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Equal(TriageLabel.AgentReady, triage.Label);
        Assert.Equal("Clear.", triage.Reason);
        Assert.Equal(["a"], triage.AcceptanceCriteria);
        Assert.Equal(RiskLevel.Medium, triage.Risk);
    }

    [Fact]
    public void Triage_keeps_the_persons_acceptance_tests_unchanged_next_to_its_own_criteria()
    {
        string[] tests = ["given a, when b, then c", "given x, when y, then z", "given a, when b, then c"];
        var run = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "own" }, risk = "low" });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _, tests));
        Assert.Equal(tests, triage.AcceptanceTests);
        Assert.Equal(["own"], triage.AcceptanceCriteria);
    }

    [Fact]
    public void A_task_with_acceptance_tests_stays_agent_ready_when_triage_adds_no_criteria()
    {
        var run = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = Array.Empty<string>(), risk = "low" });

        Assert.True(OutputParser.TryParseTriage(run, out var withTests, out _, ["given a, when b, then c"]));
        Assert.Equal(TriageLabel.AgentReady, withTests.Label);
        Assert.Empty(withTests.AcceptanceCriteria);

        Assert.True(OutputParser.TryParseTriage(run, out var without, out _));
        Assert.Equal(TriageLabel.NeedsHuman, without.Label);
        Assert.Null(without.AcceptanceTests);
    }

    [Fact]
    public void The_triage_markdown_and_pull_request_text_mark_the_two_lists_apart()
    {
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["own"], RiskLevel.Low, AcceptanceTests: ["given a, when b, then c"]);

        var md = Autopilot.Core.Local.TriageStore.ToMarkdown("1", "T", triage);

        Assert.Contains("## Acceptance tests (from the person, unchanged)", md);
        Assert.Contains("## Acceptance criteria (from triage)", md);
        Assert.True(md.IndexOf("from the person", StringComparison.Ordinal) < md.IndexOf("from triage", StringComparison.Ordinal));
    }

    [Fact]
    public void Triage_reads_the_options_and_the_recommendation()
    {
        var run = FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which? (A) one (B) two.", acceptanceCriteria = Array.Empty<string>(), risk = "low", options = new[] { "one", " ", "two" }, recommended = 2 });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Equal(["one", "two"], triage.Options);
        Assert.Equal(2, triage.Recommended);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void A_recommendation_that_names_no_option_is_dropped(int recommended)
    {
        var run = FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which?", acceptanceCriteria = Array.Empty<string>(), risk = "low", options = new[] { "one", "two" }, recommended });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Null(triage.Recommended);
    }

    [Fact]
    public void Triage_without_options_still_parses_and_the_prompt_and_schema_ask_for_them()
    {
        var run = FakeAgentRunner.Answer(new { label = "needs-human", reason = "Which?", acceptanceCriteria = Array.Empty<string>(), risk = "low" });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Empty(triage.Options!);
        Assert.Null(triage.Recommended);
        Assert.Contains("`options`", PromptLibrary.SystemPrompt(AgentRole.Triage), StringComparison.Ordinal);
        using var schema = JsonDocument.Parse(PromptLibrary.OutputSchema(AgentRole.Triage));
        Assert.True(schema.RootElement.GetProperty("properties").TryGetProperty("recommended", out _));
    }

    [Fact]
    public void Triage_gives_the_topic_and_the_expected_write_paths_as_structured_fields()
    {
        var run = FakeAgentRunner.Answer(new
        {
            label = "agent-ready",
            reason = "Clear.",
            acceptanceCriteria = new[] { "works" },
            risk = "low",
            topic = "Settings",
            writePaths = new[] { "src\\Pool\\**", " `tests/Pool/**` ", "../outside/**", "" },
        });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Equal("settings", triage.Topic);
        Assert.Equal(["src/Pool/**", "tests/Pool/**"], triage.WritePaths);

        var unknown = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "works" }, risk = "low", topic = "gossip" });
        Assert.True(OutputParser.TryParseTriage(unknown, out var older, out _));
        Assert.Null(older.Topic);
        Assert.Empty(older.WritePaths!);

        Assert.Contains("`writePaths`", PromptLibrary.SystemPrompt(AgentRole.Triage), StringComparison.Ordinal);
        using var schema = JsonDocument.Parse(PromptLibrary.OutputSchema(AgentRole.Triage));
        Assert.True(schema.RootElement.GetProperty("properties").TryGetProperty("topic", out _));
        Assert.True(schema.RootElement.GetProperty("properties").TryGetProperty("writePaths", out _));
    }

    [Fact]
    public void Agent_ready_without_criteria_becomes_needs_human()
    {
        var run = FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Looks easy.", acceptanceCriteria = Array.Empty<string>(), risk = "low" });

        Assert.True(OutputParser.TryParseTriage(run, out var triage, out _));
        Assert.Equal(TriageLabel.NeedsHuman, triage.Label);
        Assert.Contains("no acceptance criteria", triage.Reason);
    }

    [Fact]
    public void Unknown_risk_is_high_and_bad_label_fails()
    {
        Assert.True(OutputParser.TryParseTriage(FakeAgentRunner.Answer(new { label = "needs-human", reason = "r", acceptanceCriteria = Array.Empty<string>(), risk = "?" }), out var triage, out _));
        Assert.Equal(RiskLevel.High, triage.Risk);

        Assert.False(OutputParser.TryParseTriage(FakeAgentRunner.Answer(new { label = "maybe" }), out _, out var error));
        Assert.Contains("maybe", error);
    }

    [Fact]
    public void Review_and_self_review_from_text_with_a_json_block()
    {
        Assert.True(OutputParser.TryParseReview(Text("Here you go:\n```json\n{\"verdict\": \"request-changes\", \"findings\": [{\"severity\": \"major\", \"file\": \"src/A.cs\", \"line\": 7, \"text\": \"off by one\", \"scenario\": \"n = 3 returns 2.\", \"fix\": \"Use <= instead of <.\"}]}\n```"), out var review, out _));
        Assert.Equal(ReviewVerdict.RequestChanges, review.Verdict);
        Assert.Equal(["src/A.cs:7: off by one Fails when: n = 3 returns 2. Fix: Use <= instead of <."], review.Findings);

        Assert.True(OutputParser.TryParseSelfReview(Text("{\"summary\": \"Did it.\", \"testsThatProveIt\": [\"T1\"], \"doubts\": []}"), out var self, out _));
        Assert.Equal("Did it.", self.Summary);
        Assert.Equal(["T1"], self.TestsThatProveIt);

        Assert.False(OutputParser.TryParseReview(Text("no json here"), out _, out var error));
        Assert.Contains("no JSON", error);
    }

    [Fact]
    public void Review_reads_pre_existing_problems()
    {
        Assert.True(OutputParser.TryParseReview(Text("{\"verdict\": \"approve\", \"findings\": [], \"preExisting\": [\"src/B.cs: old bug\"]}"), out var review, out _));
        Assert.Equal(["src/B.cs: old bug"], review.PreExisting);

        Assert.True(OutputParser.TryParseReview(Text("{\"verdict\": \"approve\", \"findings\": []}"), out var none, out _));
        Assert.Null(none.PreExisting);
    }

    [Fact]
    public void A_review_that_contradicts_a_persons_note_is_sent_back_and_holds_auto_merge()
    {
        // The note says design B, the reviewer says the change builds design A: an approve is turned into request-changes.
        Assert.True(OutputParser.TryParseReview(Text("{\"verdict\": \"approve\", \"findings\": [], \"contradictsPerson\": {\"flag\": true, \"reason\": \"the note asks for design B, the change builds design A\"}}"), out var review, out _));
        Assert.Equal(ReviewVerdict.RequestChanges, review.Verdict);
        Assert.Contains("design B", Assert.Single(review.Findings), StringComparison.Ordinal);
        Assert.Equal("the note asks for design B, the change builds design A", review.ContradictsPerson);
        var options = new Autopilot.Core.PullRequests.AutoMergeOptions(true, [], []);
        var why = Autopilot.Core.PullRequests.AutoMergeRules.WhyNot(options, "001", string.Empty, [], string.Empty, string.Empty, null, review.ContradictsPerson);
        Assert.Contains("person's note", why, StringComparison.Ordinal);

        // Not set (flag false or absent): the verdict and auto-merge behave as before.
        Assert.True(OutputParser.TryParseReview(Text("{\"verdict\": \"approve\", \"findings\": [], \"contradictsPerson\": {\"flag\": false, \"reason\": \"\"}}"), out var ok, out _));
        Assert.Equal(ReviewVerdict.Approve, ok.Verdict);
        Assert.Null(ok.ContradictsPerson);
        Assert.Null(Autopilot.Core.PullRequests.AutoMergeRules.WhyNot(options, "001", string.Empty, [], string.Empty, string.Empty, null, ok.ContradictsPerson));
    }

    [Fact]
    public void A_diff_that_touches_a_needs_person_path_is_not_auto_merged()
    {
        var options = new Autopilot.Core.PullRequests.AutoMergeOptions(true, [], []);
        var diff = "diff --git a/src/Autopilot.Core/Prompts/reviewer.md b/src/Autopilot.Core/Prompts/reviewer.md\n--- a/src/Autopilot.Core/Prompts/reviewer.md\n+++ b/src/Autopilot.Core/Prompts/reviewer.md\n@@ -1 +1 @@\n-a\n+b\n";
        var why = Autopilot.Core.PullRequests.AutoMergeRules.WhyNot(options, "001", diff, ["src/Autopilot.Core/Prompts/reviewer.md"], string.Empty, string.Empty);
        Assert.StartsWith("not auto-merged:", why, StringComparison.Ordinal);
        Assert.Contains("reviewer.md", why, StringComparison.Ordinal);

        var other = diff.Replace("src/Autopilot.Core/Prompts/reviewer.md", "src/Other.cs", StringComparison.Ordinal);
        Assert.Null(Autopilot.Core.PullRequests.AutoMergeRules.WhyNot(options, "001", other, ["src/Other.cs"], string.Empty, string.Empty));
    }

    [Fact]
    public void Review_rejects_a_pre_existing_field_that_is_not_a_string_array()
    {
        Assert.False(OutputParser.TryParseReview(Text("{\"verdict\": \"approve\", \"findings\": [], \"preExisting\": \"old\"}"), out _, out var error));
        Assert.Contains("preExisting", error);
        Assert.False(OutputParser.TryParseReview(Text("{\"verdict\": \"approve\", \"findings\": [], \"preExisting\": [1]}"), out _, out error));
        Assert.Contains("preExisting", error);
    }

    [Fact]
    public void Pre_existing_problems_are_not_findings_and_leave_the_verdict_alone()
    {
        Assert.True(OutputParser.TryParseReview(Text("{\"verdict\": \"approve\", \"findings\": [], \"notes\": [\"nit\"], \"preExisting\": [\"src/B.cs: old bug\"]}"), out var review, out _));
        Assert.Empty(review.Findings);
        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.Equal(["nit"], review.Notes);
        Assert.Equal(["src/B.cs: old bug"], review.PreExisting);
    }
}
