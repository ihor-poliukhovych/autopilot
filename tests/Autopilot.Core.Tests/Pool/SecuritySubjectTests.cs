using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Prompts;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Spec;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0345: the hold judges a finished change by its subject and names what it found; a gap brings the search of the body back.</summary>
public sealed class SecuritySubjectTests
{
    private const string Forbids = "Import them.\n\nDo not change anything about tokens or access.";

    private static readonly TaskQuestion Answered = Question("Which prices?", "Closing prices.");

    private static readonly FileChange Plain = new("src/Prices/Import.cs", FileChangeKind.Modified, 1, 0);

    private static readonly string[] RiskPaths = ["**/*Auth*/**", "!**/*Author*/**", "db/**"];

    private static TaskQuestion Question(string text, string? answer) =>
        new(text, DateTimeOffset.UnixEpoch, answer, answer is null ? null : DateTimeOffset.UnixEpoch.AddHours(1));

    private static WorkItem Item(string title = "Import daily prices", string body = Forbids, params string[] labels) => new("1", title, body, labels);

    private static string? Hold(WorkItem item, IReadOnlyList<TaskQuestion>? questions = null, IReadOnlyList<FileChange>? changes = null,
        string[]? writePaths = null, string[]? taskPaths = null, string[]? localAnswers = null, RiskLevel risk = RiskLevel.Low, bool rated = true)
    {
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", [], risk, WritePaths: writePaths, TaskPaths: taskPaths) { RatedForHold = rated };
        var sources = SecuritySources.Read(item, _ => questions ?? [Answered], _ => localAnswers ?? [], triage, changes ?? [Plain], RiskPaths);
        return NeedsPersonHold.AnsweredSecurity(item, () => true, sources)?.Message;
    }

    private static void AssertNames(string sign, string? message)
    {
        Assert.NotNull(message);
        Assert.Contains($"({sign})", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_prohibition_in_the_body_is_no_sign_of_security() => Assert.Null(Hold(Item()));

    [Theory]
    [InlineData(RiskLevel.Low, false)]
    [InlineData(RiskLevel.Medium, false)]
    [InlineData(RiskLevel.High, true)]
    [InlineData((RiskLevel)7, true)]
    public void A_word_in_the_body_counts_only_for_a_task_triage_did_not_rate_low_or_medium(RiskLevel risk, bool held)
    {
        var message = Hold(Item(), risk: risk);

        if (held)
        {
            AssertNames("the word `tokens` in the description of a high-risk task", message);
        }
        else
        {
            Assert.Null(message);
        }

        // High risk alone is no sign, and a sign that is there keeps its own place.
        Assert.Null(Hold(Item(body: "Import them."), risk: risk));
        AssertNames("the word `Login` in the title", Hold(Item("Login page"), risk: risk));
    }

    [Theory]
    [InlineData("\"risk\": \"high\",", "the description of a high-risk task")]
    [InlineData("", "the description of a high-risk task")]
    [InlineData("\"risk\": \"medium\",", null)]
    [InlineData("\"Risk\": \"low\",", null)]
    public void A_stored_triage_without_a_risk_counts_as_high_risk(string stored, string? place)
    {
        var record = TriageStore.ReadRecord("""{"id":"1","title":"T","triagedAt":"2027-01-01T00:00:00Z","result":{"label":"agent-ready",RISK"reason":"ok","acceptanceCriteria":[]}}"""
            .Replace("RISK", stored, StringComparison.Ordinal));

        var message = Hold(Item(), risk: record!.Result.Risk);

        Assert.Equal(place is not null, message?.Contains(place ?? string.Empty, StringComparison.Ordinal) ?? false);
    }

    [Fact]
    public void An_answer_of_triage_without_a_readable_risk_counts_as_high_risk()
    {
        foreach (var risk in new[] { string.Empty, "\"risk\":\"unclear\",", "\"risk\":null," })
        {
            var json = System.Text.Json.JsonDocument.Parse($$"""{"label":"agent-ready",{{risk}}"reason":"ok","acceptanceCriteria":["A"]}""").RootElement;
            var run = new AgentRunResult(true, "done", json, 1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

            Assert.True(OutputParser.TryParseTriage(run, out var triage, out var error), error);
            Assert.NotNull(Hold(Item(), risk: triage!.Risk));
        }
    }

    [Fact]
    public void The_reason_names_the_word_and_the_place()
    {
        AssertNames("the word `Login` in the title", Hold(Item("Login page")));
        AssertNames("the word `permissions` in the question of triage", Hold(Item(), [Question("Which permissions?", "None.")]));
        AssertNames("the word `jwt` in the answer", Hold(Item(), [Question("Which scope?", "Replace the jwt.")]));
        AssertNames("the word `Login` in the title; the word `jwt` in the answer", Hold(Item("Login page"), [Question("Which scope?", "Replace the jwt.")]));
    }

    [Fact]
    public void Every_question_and_answer_counts_not_only_the_newest()
    {
        AssertNames("the word `password` in the question of triage", Hold(Item(), [Question("Store the password?", null), Answered]));
        AssertNames("the word `password` in the answer", Hold(Item(), [Question("What else?", "The password form."), Answered]));
        AssertNames("the word `password` in the answer", Hold(Item(), localAnswers: [TriageAnswer.CommentBody("Also the password form.")]));
    }

    [Fact]
    public void A_later_answer_in_the_text_counts_up_to_what_the_pool_wrote_after_it()
    {
        var body = Forbids + "\n\n" + TriageAnswer.SectionHeading + "\n\nClosing prices.\n";
        Assert.Null(Hold(Item(body: body)));
        AssertNames("the word `password` in the answer", Hold(Item(body: body + "\n" + TriageAnswer.SectionHeading + "\n\n## Two things\n\nThe password form.\n")));

        // Not an answer: the Spec section and the notes for the next attempt.
        Assert.Null(Hold(Item(body: SpecSection.Write(body, new SpecContent(["No token is logged."], [], null, [])))));
        Assert.Null(Hold(InvestigationBrief(body)));
        Assert.Null(Hold(Item(body: body.ReplaceLineEndings("\r\n") + "\r\n" + PipelinePoolTasks.NextAttemptNotePrefix + " leave the tokens alone\r\n")));
        Assert.Null(Hold(Item(body: body + "\n" + PipelinePoolTasks.NextAttemptNotePrefix + " leave the tokens alone\n")));
        Assert.Null(Hold(Item(body: body + PoolNotesWorkItemSource.Marker + "leave the tokens alone")));
    }

    private static WorkItem InvestigationBrief(string body) =>
        Item(body: body + "\n" + Autopilot.Core.Investigate.InvestigationStore.BriefHeading + "\n\nLeave the tokens alone.\n");

    [Theory]
    [InlineData("Closing prices.\n\n## Spec\n\nAlso the password form.")]
    [InlineData("Closing prices.\n\n<marker>Also the password form.")]
    [InlineData("Closing prices.\n\n<note> also change the password form.")]
    [InlineData("Closing prices, and the password form.")]
    public void A_later_answer_that_holds_a_heading_or_a_note_of_the_pool_itself_is_searched_whole(string second)
    {
        var first = Forbids + "\n\n" + TriageAnswer.SectionHeading + "\n\nClosing prices.\n";
        second = second.Replace("<marker>", PoolNotesWorkItemSource.Marker, StringComparison.Ordinal)
            .Replace("<note>", PipelinePoolTasks.NextAttemptNotePrefix, StringComparison.Ordinal);

        AssertNames("the word `password` in the answer", Hold(Item(body: first + "\n" + TriageAnswer.SectionHeading + "\n\n" + second + "\n")));
    }

    [Theory]
    [InlineData("src/Login/LoginController.cs", true)]
    [InlineData("src/Accounts/PasswordHasher.cs", true)]
    [InlineData("src/Tokens/JwtValidator.cs", true)]
    [InlineData("src/Identity/SignIn.cs", true)]
    [InlineData("src/Permissions/RolePolicy.cs", true)]
    [InlineData("src/web/auth.ts", true)]
    [InlineData("src/Crypto/Encryption.cs", true)]
    [InlineData("src/web/signIn.ts", true)]
    [InlineData("src/web/sign_in_form.ts", true)]
    [InlineData("src/web/useOAuth2.ts", true)]
    [InlineData("src/OpenIdClient.cs", true)]
    [InlineData("src/JWTReader.cs", true)]
    [InlineData("src/Author/List.cs", false)]
    [InlineData("src/Tokenizer/Words.cs", false)]
    [InlineData("src/Design/Insight.cs", false)]
    [InlineData("src/Identity/User.cs", false)]
    [InlineData("src/Crypto/Hash.cs", false)]
    [InlineData("src/Session/Cookie.cs", false)]
    public void A_changed_file_named_after_security_counts_when_the_text_has_a_word_too(string path, bool held)
    {
        FileChange[] changes = [Plain, new(path, FileChangeKind.Modified, 1, 0)];

        var message = Hold(Item(), changes: changes, risk: RiskLevel.Medium);

        if (held)
        {
            AssertNames($"the word `tokens` in the text of the task and a changed file named after security: `{path}`", message);
        }
        else
        {
            Assert.Null(message);
        }

        // design/tokens.css or TokenUsage.cs in a task without such a word is no sign.
        Assert.Null(Hold(Item(body: "Import them."), changes: changes));
    }

    [Theory]
    [InlineData(RiskLevel.Low)]
    [InlineData(RiskLevel.Medium)]
    public void A_rating_given_without_the_rule_of_the_hold_does_not_count(RiskLevel risk)
    {
        AssertNames("the word `tokens` in the text of the task, searched because its risk was rated without the rule of this hold", Hold(Item(), risk: risk, rated: false));
        Assert.Null(Hold(Item(body: "Import them."), risk: risk, rated: false));
    }

    [Fact]
    public void A_stored_triage_from_before_the_field_is_not_rated_for_the_hold_and_is_not_stale()
    {
        const string stored = """{"id":"1","title":"T","triagedAt":"2027-01-01T00:00:00Z","result":{"label":"agent-ready","risk":"low","reason":"ok","acceptanceCriteria":[]MORE},"promptVersion":"VERSION"}""";
        static TriageStore.TriageRecord Read(string more) => TriageStore.ReadRecord(stored.Replace("MORE", more, StringComparison.Ordinal)
            .Replace("VERSION", TriagePromptVersion.Current, StringComparison.Ordinal))!;

        Assert.False(Read(string.Empty).Result.RatedForHold);
        Assert.True(Read(",\"ratedForHold\":true").Result.RatedForHold);
        // No stored triage runs again because of the field.
        Assert.False(TriagePromptVersion.IsStale(Read(string.Empty).PromptVersion));
    }

    [Fact]
    public void The_outcome_of_an_investigation_is_not_rated_for_the_hold()
    {
        var report = new Autopilot.Core.Investigate.InvestigationReport("A", [], "one file", [], "", Autopilot.Core.Investigate.InvestigationOutcome.AgentReady,
            "", [], null, "", "Change it.", ["A"], ["src/Prices/**"], RiskLevel.Low, []);

        Assert.False(Autopilot.Core.Investigate.InvestigationTransitions.Apply(report).RatedForHold);
    }

    [Fact]
    public void Triage_is_told_to_rate_a_doubtful_task_high() =>
        Assert.Contains("When in doubt, or when it does both, rate it `high`.",
            PromptLibrary.TriagePrompt(Item(), earlierAnswers: [Answered]), StringComparison.Ordinal);

    [Theory]
    [InlineData("config/secrets/`@someone <img src=x>`.json", "`config/secrets/'@someone <img src=x>'.json`")]
    [InlineData("config/secrets/a\n\n# b\r\u2028\u202E.json", "`config/secrets/a # b .json`")]
    public void A_path_in_the_reason_cannot_leave_its_code_span(string path, string shown)
    {
        var message = Hold(Item(body: "Import them."), changes: [new FileChange(path, FileChangeKind.Added, 1, 0)]);

        AssertNames("a changed file that holds secrets: " + shown, message);
        Assert.Equal(2, message!.Count(c => c == '`'));
    }

    [Fact]
    public void The_security_label_counts_and_is_named() => AssertNames("the label `security`", Hold(Item(body: "Import them.", labels: "Security")));

    [Theory]
    [InlineData("src/Auth/Session.cs", "a changed file on a risk path: `src/Auth/Session.cs`")]
    [InlineData("config/secrets/prices.json", "a changed file that holds secrets: `config/secrets/prices.json`")]
    [InlineData("src/Author/List.cs", null)]
    public void A_changed_file_counts_by_the_path_rules(string path, string? sign)
    {
        var message = Hold(Item(), changes: [Plain, new FileChange(path, FileChangeKind.Modified, 1, 0)]);
        if (sign is null)
        {
            Assert.Null(message);
        }
        else
        {
            AssertNames(sign, message);
        }
    }

    [Fact]
    public void The_old_name_of_a_renamed_file_counts() =>
        AssertNames("a changed file on a risk path: `src/Auth/Session.cs`",
            Hold(Item(), changes: [new FileChange("src/Prices/Session.cs", FileChangeKind.Renamed, 0, 0, "src/Auth/Session.cs")]));

    [Fact]
    public void A_declared_write_path_on_a_risk_path_counts_wherever_it_was_declared()
    {
        const string sign = "a declared write path on a risk path: `src/Auth/**`";
        AssertNames(sign, Hold(Item(body: Forbids + "\nPaths: src/Prices/**, src/Auth/**")));
        AssertNames(sign, Hold(Item(), writePaths: ["src/Auth/**"]));
        AssertNames(sign, Hold(Item(), taskPaths: ["src/Auth/**"]));
        Assert.Null(Hold(Item(), writePaths: ["src/Prices/**"]));
        Assert.Null(Hold(Item(), taskPaths: ["src/**", "!src/Auth/**"]));
    }

    [Fact]
    public void Without_a_source_the_body_is_searched_and_the_reason_says_why()
    {
        static string Body(string why) => $"the word `tokens` in the text of the task, searched because {why}";

        AssertNames(Body("no answered question of triage is stored"), Hold(Item(), []));
        AssertNames(Body("no answered question of triage is stored"), Hold(Item(), [Question("Which prices?", null)]));
        AssertNames(Body("the list of changed files is not known"), Hold(Item(), changes: []));
        AssertNames(Body("the pool master answered a question too"), Hold(Item(body: Forbids + "\n\nAnswer: option 2 (pool master) the second\nReason: it is safe")));
        AssertNames(Body("the pool master answered a question too"), Hold(Item(body: Forbids + "\n\n" + MasterGuard.AssumedLine(1, ["the first"], "safe"))));
        AssertNames(Body("nothing else about the task was given"), NeedsPersonHold.AnsweredSecurity(Item(), () => true)?.Message);

        // The fallback is the old search, not a hold of everything.
        Assert.Null(Hold(Item(body: "Import them."), [], []));
    }

    [Theory]
    [InlineData(true, "the questions of triage could not be read")]
    [InlineData(false, "the answers to triage could not be read")]
    public void A_source_that_cannot_be_read_brings_the_search_of_the_body_back(bool questions, string why)
    {
        static IReadOnlyList<T> Fail<T>() => throw new IOException("locked");
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", [], RiskLevel.Low) { RatedForHold = true };

        var sources = SecuritySources.Read(Item(), _ => questions ? Fail<TaskQuestion>() : [Answered], _ => questions ? [] : Fail<string>(), triage, [Plain], RiskPaths);

        Assert.Equal(why, sources.Missing);
        Assert.Contains(why, NeedsPersonHold.AnsweredSecurity(Item(), () => true, sources)!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_narrow_rule_is_only_for_the_hold()
    {
        // Triage and the pool master decide before a change exists, so a word in the body still counts there.
        Assert.True(SecurityTask.Is("Import daily prices", Forbids, []));
        Assert.Contains(PromptLibrary.AnsweredSecurityRule, PromptLibrary.TriagePrompt(Item(), earlierAnswers: [Answered]), StringComparison.Ordinal);
        Assert.Contains("only for the risk `high`", PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal);
        Assert.NotNull(SignalGuard.PersonReason(new PoolTaskInfo("Import daily prices", Forbids, ["src/Prices/**"], []), [], []));
    }

    [Fact]
    public void Auto_merge_is_refused_with_the_word_and_the_place()
    {
        var hold = new GateFinding(AutoMergeRules.AnsweredSecurityRule, Hold(Item("Login page"))!);
        var decision = new GateDecision(GateOutcome.Passed, []) { Warnings = [hold] };

        var why = AutoMergeRules.WhyNotRated(new AutoMergeOptions(true, [], []), "1", string.Empty, [Plain.Path], string.Empty, string.Empty,
            new ChangeRating(ChangeRating.Low, "small"), personHold: AutoMergeRules.PersonHold(decision)?.Message);

        Assert.Contains("the word `Login` in the title", why, StringComparison.Ordinal);
    }
}
