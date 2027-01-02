using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>A question a task is waiting on. <see cref="Question"/> is the triage's reason, with its options and recommendation if it has any.</summary>
/// <param name="Options">Triage's options in order; the master answers by the number (1-based) of one of them. Null or empty when triage listed none.</param>
/// <param name="Recommended">The 1-based number of the option triage recommends (the safe default); null when none.</param>
/// <param name="ByRule">Autopilot mode: the master defers only by the rules of <see cref="DeferRules"/> (ADR 0207).</param>
public sealed record MasterQuestion(string WorkItemId, string Title, string TaskText, string Question, IReadOnlyList<string>? Options = null, int? Recommended = null, bool ByRule = false);

/// <summary>
/// What the master said about a question. The pool checks it in code (see <see cref="MasterGuard"/>):
/// the master only suggests, it never has the last word on a category in <c>alwaysAsk</c>.
/// </summary>
/// <param name="Failure">The error of the master run when it could not run at all (for example a usage limit); null otherwise.</param>
/// <param name="NoAnswer">True when the master run failed or gave no structured answer: the pool asks again after a pause.</param>
/// <param name="Rule">By-rule questions only: the rule of <see cref="DeferRules"/> the master defers by, or null or <c>none</c>.</param>
/// <param name="Adr">By-rule questions only: the answer sets an internal contract that the change records in an ADR.</param>
public sealed record MasterAnswer(bool Decide, int? Option, string Answer, string Reason, string Category, bool Reversible, string? Failure = null, bool NoAnswer = false,
    string? Rule = null, bool Adr = false);

public enum FailureKind
{
    /// <summary>The machine, the network or the subscription, not the task.</summary>
    Infrastructure,

    /// <summary>The task itself: the agent did not manage it.</summary>
    Task,

    /// <summary>A defect in Autopilot, not in the task.</summary>
    AutopilotDefect,

    /// <summary>The agent-run budget is used up. Not a failure of the task: it stays queued and the pool stops.</summary>
    Budget,

    /// <summary>
    /// The master run itself failed or gave no structured answer: nothing is known about the failure, so the
    /// task is not blamed. The pool asks again after a pause, and pauses like for infrastructure when every try failed.
    /// </summary>
    Helper,
}

public sealed record FailureInfo(string WorkItemId, string Title, string Outcome, string Message, string? LogExcerpt);

public sealed record FailureVerdict(FailureKind Kind, string Notes, string Reason, string? BugTitle);

/// <summary>The role that answers needs-human questions and classifies failures while nobody is watching.</summary>
public interface IPoolMaster
{
    Task<MasterAnswer> DecideAsync(MasterQuestion question, CancellationToken ct);

    Task<FailureVerdict> ClassifyFailureAsync(FailureInfo failure, CancellationToken ct);

    /// <summary>
    /// Reads why a task with used-up retries failed and says whether one more attempt makes sense.
    /// <see cref="ParkReviewGuard"/> checks the answer. A master that cannot do this leaves the task to a person.
    /// </summary>
    Task<ParkReview> ReviewParkAsync(ParkReviewQuestion question, CancellationToken ct) =>
        Task.FromResult(new ParkReview(ParkVerdicts.Person, null, null, string.Empty, "The pool master cannot review failed tasks."));

    /// <summary>Looks in the code for the proof of each acceptance criterion of a task triage calls already done.</summary>
    Task<DoneCheck> VerifyDoneAsync(DoneQuestion question, CancellationToken ct) => Task.FromResult(new DoneCheck([]));

    /// <summary>
    /// Chooses the final outcome of a task whose budget is used up, from the closed list of <see cref="BudgetOutcomes"/>.
    /// <see cref="BudgetEndGuard"/> checks the answer. A master that cannot do this leaves the task to a person.
    /// </summary>
    Task<BudgetEndAnswer> DecideBudgetEndAsync(BudgetEndQuestion question, CancellationToken ct) =>
        Task.FromResult(new BudgetEndAnswer(BudgetOutcomes.Person, "The pool master cannot choose a final outcome."));

    /// <summary>
    /// Says what to do about a running task the self-check signalled as stuck (ADR 0054), from the closed list of
    /// <see cref="SignalOutcomes"/>. <see cref="SignalGuard"/> checks the answer. A master that cannot do this leaves the task as it is.
    /// </summary>
    Task<SignalAnswer> DecideSignalAsync(SignalQuestion question, CancellationToken ct) =>
        Task.FromResult(new SignalAnswer(SignalOutcomes.Leave, "The pool master cannot decide about task signals."));

    /// <summary>
    /// Reads the open tasks of a group and proposes <c>depends-on</c> links between them. Read only: no worktree, no writes.
    /// <see cref="DependencyLinks.Check"/> checks the answer. A master that cannot do this proposes nothing.
    /// </summary>
    Task<LinkProposal> ProposeLinksAsync(IReadOnlyList<LinkPlanTask> tasks, CancellationToken ct) =>
        Task.FromResult(new LinkProposal([], "The pool master cannot propose links."));
}

/// <summary>Code that checks the master's answer. The model suggests, the code decides what is allowed.</summary>
public static class MasterGuard
{
    /// <summary>What the safety net found: the <c>alwaysAsk</c> category and a sentence that names the match.</summary>
    public sealed record SafetyHit(string Category, string Reason);

    // Real signals of a secret in the text. A word such as "secret" or "password" alone is not one.
    private static readonly (Regex Pattern, string What)[] SecretShapes =
    [
        (new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled), "a private key block"),
        (new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled), "an AWS access key id"),
        (new Regex(@"\bgh[pousr]_[A-Za-z0-9]{30,}\b", RegexOptions.Compiled), "a GitHub token"),
        (new Regex(@"\bsk-[A-Za-z0-9_\-]{20,}", RegexOptions.Compiled), "an API key (sk-...)"),
        (new Regex(@"\bxox[abprs]-[A-Za-z0-9\-]{10,}", RegexOptions.Compiled), "a Slack token"),
        (new Regex(@"\beyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.", RegexOptions.Compiled), "a JSON web token"),
    ];

    private static readonly Regex AssignedSecret = new(
        @"\b(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?token|client[_-]?secret)\s*[:=]\s*[""']?([^\s""'<>{}\[\]`]{12,})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // Files whose change is always a person's call, with the category it belongs to.
    private static readonly (string Pattern, string Category, string Name)[] SensitivePaths =
    [
        ("**/.env", PoolCategories.Secrets, "an environment file with secrets"),
        ("**/.env.*", PoolCategories.Secrets, "an environment file with secrets"),
        ("**/*.pem", PoolCategories.Secrets, "a key or certificate file"),
        ("**/*.pfx", PoolCategories.Secrets, "a key or certificate file"),
        ("**/*.key", PoolCategories.Secrets, "a key or certificate file"),
        ("**/secrets/**", PoolCategories.Secrets, "a secrets folder"),
        ("**/migrations/**", PoolCategories.StoredData, "database migrations"),
        (".autopilot/**", PoolCategories.Rules, "the project's Autopilot rules and settings"),
        ("CLAUDE.md", PoolCategories.Rules, "the agent rules file"),
        ("AGENTS.md", PoolCategories.Rules, "the agent rules file"),
    ];

    /// <summary>
    /// A narrow check that runs before any model is asked, only for real signals: a secret value in the text
    /// (a key block, a known token shape, <c>password=...</c> with a value) or a change to files in a sensitive
    /// path. A word such as "settings" or "rules" in the text is not a signal; what a question is about comes
    /// from triage and the master as a structured field. <paramref name="writePaths"/> are the paths the task
    /// is expected to write (leave empty when only the project's default paths are known). Only categories in
    /// <paramref name="alwaysAsk"/> count. The reason names the match but never repeats a secret value.
    /// </summary>
    public static SafetyHit? SafetyNet(string text, IReadOnlyList<string> writePaths, IReadOnlyList<string> alwaysAsk)
    {
        if (alwaysAsk.Contains(PoolCategories.Secrets, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var (pattern, what) in SecretShapes)
            {
                if (pattern.IsMatch(text))
                {
                    return new SafetyHit(PoolCategories.Secrets, $"The text contains {what}, so a person decides.");
                }
            }

            foreach (Match match in AssignedSecret.Matches(text))
            {
                var value = match.Groups[1].Value;
                if (value.Any(char.IsDigit) && value.Any(char.IsLetter))
                {
                    return new SafetyHit(PoolCategories.Secrets, $"The text assigns a value to \"{match.Value[..match.Value.IndexOfAny([':', '=']) ].Trim()}\" that looks like a real secret, so a person decides.");
                }
            }
        }

        foreach (var path in writePaths)
        {
            var clean = path.Trim().Replace('\\', '/').TrimStart('/');
            var wildcard = clean.IndexOfAny(['*', '?', '[', '{']);
            var probe = wildcard < 0 ? clean : clean[..wildcard].TrimEnd('/') + "/probe";
            foreach (var (pattern, category, name) in SensitivePaths)
            {
                if (alwaysAsk.Contains(category, StringComparer.OrdinalIgnoreCase) && Autopilot.Core.Paths.GlobMatcher.IsMatch(probe, [pattern]))
                {
                    return new SafetyHit(category, $"The task changes {clean}, which is {name} ({category}), so a person decides.");
                }
            }
        }

        return null;
    }

    /// <summary>A reason to park the task instead of using the master's answer, or null when the answer may be used.</summary>
    public static string? ParkReason(MasterAnswer answer, IReadOnlyList<string> alwaysAsk, IReadOnlyList<string>? options = null)
    {
        if (!answer.Decide)
        {
            return $"The pool master did not decide: {answer.Reason}";
        }

        // A question with options is answered by one of them: a number outside the list, or none, is no answer.
        if (options is { Count: > 0 } && (answer.Option is not { } picked || picked < 1 || picked > options.Count))
        {
            return $"The pool master did not decide: its option {(answer.Option?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)")} is not one of the {options.Count} options.";
        }

        if (alwaysAsk.Contains(answer.Category, StringComparer.OrdinalIgnoreCase))
        {
            return $"The pool master says the question is about {answer.Category}, which is always left to a person.";
        }

        if (!answer.Reversible)
        {
            return "The pool master called the answer irreversible, so a person decides.";
        }

        if (string.IsNullOrWhiteSpace(answer.Answer) && answer.Option is null)
        {
            return "The pool master gave no answer.";
        }

        return null;
    }

    /// <summary>
    /// The guard of Autopilot mode (ADR 0207): the question stays with a person only by a rule. A master that says no but names
    /// no rule, and picked a listed option, is taken at its option. <c>Used</c> is the answer to write when <c>Park</c> is null.
    /// </summary>
    public static (string? Park, string? Rule, MasterAnswer Used) ByRule(MasterAnswer answer, IReadOnlyList<string> alwaysAsk, IReadOnlyList<string> options)
    {
        var rule = string.IsNullOrWhiteSpace(answer.Rule) || answer.Rule == DeferRules.None ? null : answer.Rule;
        var listed = answer.Option is { } n && n >= 1 && n <= options.Count;
        if (alwaysAsk.Contains(answer.Category, StringComparer.OrdinalIgnoreCase))
        {
            return ($"The pool master says the question is about {answer.Category}, which is always left to a person.", DeferRules.AlwaysAsk, answer);
        }

        if (rule is not null)
        {
            return ($"The pool master left it to a person ({rule}): {answer.Reason}", rule, answer);
        }

        if (options.Count > 0 ? !listed : !answer.Decide || string.IsNullOrWhiteSpace(answer.Answer))
        {
            return ($"The pool master did not decide: {answer.Reason}", DeferRules.Ambiguous, answer);
        }

        if (!answer.Reversible && !answer.Adr)
        {
            return ("The pool master called the answer irreversible, so a person decides.", DeferRules.Irreversible, answer);
        }

        var reason = answer.Adr ? answer.Reason.Trim() + " The change records this contract in a new ADR in docs/adr." : answer.Reason;
        return (null, null, answer with { Decide = true, Reason = reason });
    }

    /// <summary>The text written into the task: <c>Answer: option N (pool master)</c> with the reason.</summary>
    public static string AnswerLine(MasterAnswer answer, string reason, IReadOnlyList<string>? options = null)
    {
        var head = answer.Option is { } n ? $"{PoolStateStore.AnswerNotePrefix} option {n} (pool master)" : $"{PoolStateStore.AnswerNotePrefix} (pool master)";
        var text = new StringBuilder(head);
        if (!string.IsNullOrWhiteSpace(answer.Answer))
        {
            text.Append(' ').Append(answer.Answer.Trim().ReplaceLineEndings(" "));
        }

        text.Append("\nReason: ").Append(reason.Trim().ReplaceLineEndings(" "));
        if (answer.Option is { } chosen && options is { Count: > 0 } && chosen >= 1 && chosen <= options.Count)
        {
            // The choice as a fact, so the second triage reads it as decided.
            text.Append("\nDecided (pool master): option ").Append(chosen).Append(" — ").Append(options[chosen - 1].Trim().ReplaceLineEndings(" "));
        }

        return text.ToString();
    }

    // Words of a question about security or authentication. Narrow on purpose: the default is never applied to such a
    // question, whatever category triage gave it ("other" included).
    private static readonly Regex SecurityOrAuth = new(
        @"\b(?:auth|authn|authz|authentication|authenticate|authorization|authorisation|authorize|authorise|oauth2?|openid|saml|sso|login|log-in|sign-in|signin|password|passwords|credential|credentials|token|tokens|jwt|permission|permissions|rbac|csrf|xss|security|secure|encrypt|encrypted|encryption|vulnerability|vulnerabilities)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    /// <summary>True when the text is about security or authentication.</summary>
    public static bool IsSecurityOrAuth(string text) => SecurityOrAuth.IsMatch(text);

    /// <summary>The first word of security or authentication in the text, as it is written there; null when there is none.</summary>
    public static string? SecurityWord(string text) => SecurityOrAuth.Match(text) is { Success: true } match ? match.Value : null;

    /// <summary>True when the file is one of the sensitive paths that hold secrets (an environment file, a key, a secrets folder).</summary>
    public static bool IsSecretPath(string path) =>
        SensitivePaths.Any(s => s.Category == PoolCategories.Secrets && Autopilot.Core.Paths.GlobMatcher.IsMatch(path, [s.Pattern]));

    /// <summary>True when one of the paths the task writes matches a risk path (a glob counts through the folder it starts in).</summary>
    public static bool TouchesRiskPath(IReadOnlyList<string> paths, IReadOnlyList<string> riskPaths)
    {
        if (riskPaths.Count == 0)
        {
            return false;
        }

        foreach (var path in paths)
        {
            var clean = path.Trim().Replace('\\', '/').TrimStart('/');
            var wildcard = clean.IndexOfAny(['*', '?', '[', '{']);
            var probe = wildcard < 0 ? clean : clean[..wildcard].TrimEnd('/') + "/probe";
            if (Autopilot.Core.Paths.GlobMatcher.IsMatch(probe, riskPaths))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The first line of an assumption written into the task when the default option is applied.</summary>
    public const string AssumedPrefix = "Assumed (pool master):";

    /// <summary>The text written into the task when the default option is applied instead of parking.</summary>
    public static string AssumedLine(int option, IReadOnlyList<string> options, string reason) =>
        $"{AssumedPrefix} option {option} — {options[option - 1].Trim().ReplaceLineEndings(" ")}\nReason: {reason.Trim().ReplaceLineEndings(" ")}";

    /// <summary>Removes the answer blocks the master wrote, so a person's undo makes the task a question again.</summary>
    public static string RetractAnswers(string body)
    {
        var lines = body.ReplaceLineEndings("\n").Split('\n').ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartsWith(AssumedPrefix, StringComparison.Ordinal))
            {
                var stop = i + 1 < lines.Count && lines[i + 1].StartsWith("Reason:", StringComparison.Ordinal) ? i + 1 : i;
                lines.RemoveRange(i, stop - i + 1);
                i--;
                continue;
            }

            if (!lines[i].StartsWith("Answer:", StringComparison.Ordinal) || !lines[i].Contains("(pool master)", StringComparison.Ordinal))
            {
                continue;
            }

            var end = i + 1 < lines.Count && lines[i + 1].StartsWith("Reason:", StringComparison.Ordinal) ? i + 1 : i;
            if (end + 1 < lines.Count && lines[end + 1].StartsWith("Decided (pool master):", StringComparison.Ordinal))
            {
                end++;
            }

            lines.RemoveRange(i, end - i + 1);
            i--;
        }

        return string.Join('\n', lines).TrimEnd();
    }
}

/// <summary>The master as a Claude Code run (<c>claude -p</c>) with read-only tools.</summary>
public sealed class ClaudePoolMaster(
    IAgentRunner runner,
    PoolMasterConfig config,
    string workingDirectory,
    string runFolder,
    string rules,
    Git.GitClient? git = null,
    Func<string?>? integrationBranch = null,
    string? worktreeRoot = null,
    Runs.AgentRunRecorder? recorder = null) : IPoolMaster
{
    /// <summary>Name prefix of the master's worktree; '@' cannot appear in an id, and it differs from "@triage".</summary>
    public const string WorktreeNamePrefix = "@master-";

    private const string AnswerSchema = """
        {"type":"object","additionalProperties":false,
         "required":["decide","option","answer","reason","category","reversible"],
         "properties":{
           "decide":{"type":"boolean","description":"false when a person must answer"},
           "option":{"type":["integer","null"],"description":"number of the chosen option, when the question lists options"},
           "answer":{"type":"string","description":"the answer in one or two sentences"},
           "reason":{"type":"string","description":"why this answer, in one or two sentences"},
           "category":{"type":"string","enum":["secrets","stored-data","contracts","paid","settings","rules","other"]},
           "reversible":{"type":"boolean","description":"true when the answer can be changed later without harm"}}}
        """;

    private const string ByRuleSchema = """
        {"type":"object","additionalProperties":false,
         "required":["decide","option","answer","reason","category","reversible","rule","adr"],
         "properties":{
           "decide":{"type":"boolean","description":"false only when one of the rules applies"},
           "option":{"type":["integer","null"],"description":"number of the chosen option, when the question lists options"},
           "answer":{"type":"string","description":"the answer in one or two sentences"},
           "reason":{"type":"string","description":"why this answer, in one or two sentences"},
           "category":{"type":"string","enum":["secrets","stored-data","contracts","paid","settings","rules","other"]},
           "reversible":{"type":"boolean","description":"true when the answer can be changed later without harm"},
           "rule":{"type":"string","enum":["none","security","money","outside-write","proposed-adr","ambiguous"],"description":"the rule that leaves the question to a person; none when you decide"},
           "adr":{"type":"boolean","description":"true when the answer sets an internal contract that the change must record in an ADR"}}}
        """;

    internal const string ByRulePrompt = """
        You are the pool master of Autopilot. Nobody is watching. A task waits on a question. Decide it: choose the answer
        that is safest and easiest to undo, using the project rules and the task text. If the question lists options and a
        recommendation, prefer the recommendation unless it breaks a rule, and answer by setting option to the number of one
        listed option.
        A question that says a person must decide or approve is not a reason to leave it. Neither is a label such as idea.
        Leave a question to a person (decide false) only by one of these rules, and name it in "rule":
        - security: security, authentication, secrets, or loosening a check of the merge gate, a risk path or a protected path.
        - money: money, billing, accounts or access for a person or a service.
        - outside-write: a write to an outside service that the project has not allowed.
        - proposed-adr: a proposed (not accepted) ADR says that a person must accept it.
        - ambiguous: it is really unclear what the owner wants, and the task text and the project rules do not settle it.
        Otherwise set rule to "none". Classify the question into one category; use "other" unless the decision itself is about
        one of them. "contracts" is a public API or file format that others depend on. An internal contract (a command line
        option, a file format, a config key) is "other": decide it and set adr to true, so the change records it in an ADR.
        Set reversible to false when the answer cannot be undone cheaply, such as deleting data.
        Never invent facts about secrets, money, stored data or public contracts.
        """;

    private const string FailureSchema = """
        {"type":"object","additionalProperties":false,
         "required":["kind","reason","notes","bugTitle"],
         "properties":{
           "kind":{"type":"string","enum":["infrastructure","task","autopilot-defect"]},
           "reason":{"type":"string"},
           "notes":{"type":"string","description":"for kind task: what the next attempt should do differently"},
           "bugTitle":{"type":["string","null"],"description":"for kind autopilot-defect: a short title for the bug task"}}}
        """;

    private const string ReviewSchema = """
        {"type":"object","additionalProperties":false,
         "required":["verdict","commit","cites","notes","reason"],
         "properties":{
           "verdict":{"type":"string","enum":["base-fixed","unstable","real","person"]},
           "commit":{"type":["string","null"],"description":"for base-fixed: the hash of the newer commit that fixed it, from the list given"},
           "cites":{"type":["string","null"],"description":"for real: the full name of one failed test, or 'finding N' for the Nth review finding"},
           "notes":{"type":"string","description":"for real: exactly what the next attempt must change"},
           "reason":{"type":"string","description":"one line a person can act on"}}}
        """;

    private const string ReviewPrompt = """
        You are the pool master of Autopilot. A task failed as often as it may, and it waits for a person. Read the
        facts, which code collected, and the code if you need to. Give one verdict:
        - base-fixed: the failed tests were broken in the base, and a newer commit from the list fixed them. Name it.
        - unstable: the failed tests fail by chance, not because of this task.
        - real: the task's change is wrong or unfinished, and you can say exactly what one more attempt must do.
          Cite one failed test by its full name, or a review finding as "finding N". In the notes quote the failing
          assertion or the finding and name the file to change; general advice is not enough.
        - person: anything else. Always choose person when the task needs a secret, money, a step that cannot be
          undone, a choice between sources that contradict each other, or a decision about security design, and when
          you are not sure that one more attempt would succeed.
        Code checks your verdict against the facts and refuses an attempt they do not support.
        """;

    private const string BudgetEndSchema = """
        {"type":"object","additionalProperties":false,
         "required":["outcome","reason","title","body","subtasks"],
         "properties":{
           "outcome":{"type":"string","enum":["split","rewrite","close","person"]},
           "reason":{"type":"string","description":"why this outcome, in one or two sentences a person can check"},
           "title":{"type":["string","null"],"description":"for rewrite: the new, simpler title"},
           "body":{"type":["string","null"],"description":"for rewrite: the whole new task text, smaller than before"},
           "subtasks":{"type":["array","null"],"description":"for split: 2 to 5 smaller tasks that together do the task",
             "items":{"type":"object","additionalProperties":false,"required":["title","body","files","after"],
               "properties":{"title":{"type":"string"},"body":{"type":"string"},
                 "files":{"type":"array","items":{"type":"string"},"description":"project-relative paths of the files this subtask is expected to change"},
                 "after":{"type":"array","items":{"type":"integer"},"description":"numbers (1 is the first) of earlier subtasks that must be done before this one; empty when none"}}}}}}
        """;

    internal const string BudgetEndPrompt = """
        You are the pool master of Autopilot. Nobody is watching. A task used up its whole budget of agent runs or time
        and did not finish; trying it again as it is would only spend more. Choose its final outcome, once:
        - split: the task is too large. Give 2 to 5 smaller tasks that together do it, each with a title and a text
          that an agent can finish alone, in the order they should be done. For each one list the files you expect it
          to change: subtasks that share a file run one after the other, the others run at the same time. When a
          subtask should change only some files, end its text with one line "Paths: " followed by
          comma-separated globs only, such as "Paths: src/Autopilot.Core/Config/**, tests/**", with
          no notes, parentheses or free text on that line.
        - rewrite: the task text is unclear or asks for too much. Give a simpler, smaller title and text.
        - close: the task should not be done (it is done already, obsolete, or contradicts the project). Say why.
        - person: anything else, and whenever the task needs a secret, money, a step that cannot be undone, or a
          decision about security design, or when you are not sure.
        Code checks your answer and leaves the task to a person when the answer does not hold.
        """;

    private const string DoneSchema = """
        {"type":"object","additionalProperties":false,
         "required":["criteria"],
         "properties":{
           "criteria":{"type":"array","items":{"type":"object","additionalProperties":false,
             "required":["criterion","met","file","line","test","note"],
             "properties":{
               "criterion":{"type":"integer","description":"the number of the criterion"},
               "met":{"type":"boolean"},
               "file":{"type":"string","description":"project-relative path of the file that meets it"},
               "line":{"type":"integer"},
               "test":{"type":"string","description":"full name of a test that shows it: Namespace.Class.Method; empty when there is none"},
               "note":{"type":"string","description":"when not met or not shown by a test: what is missing"}}}}}}
        """;

    private const string DonePrompt = """
        You are the pool master of Autopilot. Triage says a task is already done. Check each numbered acceptance
        criterion in the code. For each one give the file and line that meet it and the full name of a test that
        would fail without it. Say met only when you read that code and that test. A test that does not check the
        criterion is no proof: say what is missing instead. Code checks that the files and tests exist and runs the tests.
        """;

    public async Task<ParkReview> ReviewParkAsync(ParkReviewQuestion question, CancellationToken ct)
    {
        var evidence = question.Evidence;
        var prompt = new StringBuilder()
            .AppendLine("Task " + question.WorkItemId + ": " + question.Title)
            .AppendLine()
            .AppendLine("Task text:").AppendLine(question.TaskText)
            .AppendLine()
            .AppendLine("Why it is parked:").AppendLine(question.ParkReason)
            .AppendLine()
            .AppendLine("Tests that failed (also when run again alone):");
        if (evidence.FailedTests.Count == 0)
        {
            prompt.AppendLine("(none known)");
        }

        foreach (var test in evidence.FailedTests)
        {
            prompt.AppendLine($"- {test.Name}: the task {(test.ChangedByTask ? "changed its file" : "did not change its file")}; flaky in {test.FlakyElsewhere} other run(s)");
            if (test.Message.Length > 0)
            {
                prompt.AppendLine("  what it printed:").AppendLine("    " + test.Message.ReplaceLineEndings("\n    "));
            }
            foreach (var commit in test.LaterCommits)
            {
                prompt.AppendLine($"    newer commit on the base that changed the file: {commit.Hash} {commit.Subject}");
            }
        }

        prompt.AppendLine().AppendLine("Review findings:");
        for (var i = 0; i < evidence.ReviewFindings.Count; i++)
        {
            prompt.AppendLine($"{i + 1}. {evidence.ReviewFindings[i]}");
        }

        prompt.AppendLine().AppendLine("Project rules:").AppendLine(string.IsNullOrWhiteSpace(rules) ? "(none given)" : rules);
        var (result, error) = await RunAsync(ReviewPrompt, prompt.ToString(), ReviewSchema, "review-" + question.WorkItemId, question.WorkItemId, ct).ConfigureAwait(false);
        if (result is not { } json)
        {
            return new ParkReview(ParkVerdicts.Person, null, null, string.Empty, "The master run failed or gave no structured answer.", error);
        }

        return new ParkReview(Text(json, "verdict"), NullIfEmpty(Text(json, "commit")), NullIfEmpty(Text(json, "cites")), Text(json, "notes"), Text(json, "reason"));
    }

    public async Task<DoneCheck> VerifyDoneAsync(DoneQuestion question, CancellationToken ct)
    {
        var prompt = new StringBuilder()
            .AppendLine("Task " + question.WorkItemId + ": " + question.Title)
            .AppendLine()
            .AppendLine("Task text:").AppendLine(question.TaskText)
            .AppendLine()
            .AppendLine("What triage said:").AppendLine(question.TriageReason)
            .AppendLine()
            .AppendLine("Acceptance criteria:");
        for (var i = 0; i < question.Criteria.Count; i++)
        {
            prompt.AppendLine($"{i + 1}. {question.Criteria[i]}");
        }

        if (question.Commit is not null)
        {
            prompt.AppendLine().AppendLine($"The code you can read is {question.CommitRef ?? "the base branch"} at {question.Commit[..Math.Min(8, question.Commit.Length)]}.");
        }

        var (result, error) = await RunAsync(DonePrompt, prompt.ToString(), DoneSchema, "done-" + question.WorkItemId, question.WorkItemId, ct, maxToolCalls: 40, commit: question.Commit).ConfigureAwait(false);
        if (result is not { } json || !json.TryGetProperty("criteria", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return new DoneCheck([], error);
        }

        return new DoneCheck([.. list.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object).Select(c => new DoneClaim(
            Number(c, "criterion"), Bool(c, "met"), Text(c, "file"), Number(c, "line"), Text(c, "test").Trim(), Text(c, "note")))]);
    }

    public async Task<BudgetEndAnswer> DecideBudgetEndAsync(BudgetEndQuestion question, CancellationToken ct)
    {
        var prompt = new StringBuilder()
            .AppendLine("Task " + question.WorkItemId + ": " + question.Title)
            .AppendLine()
            .AppendLine("Task text:").AppendLine(question.TaskText)
            .AppendLine()
            .AppendLine("Budget:").AppendLine(question.Budget)
            .AppendLine()
            .AppendLine("What happened in its runs:").AppendLine(string.IsNullOrWhiteSpace(question.History) ? "(nothing recorded)" : question.History)
            .AppendLine()
            .AppendLine("Project rules:").AppendLine(string.IsNullOrWhiteSpace(rules) ? "(none given)" : rules)
            .ToString();
        var (result, error) = await RunAsync(BudgetEndPrompt, prompt, BudgetEndSchema, "budget-" + question.WorkItemId, question.WorkItemId, ct).ConfigureAwait(false);
        if (result is not { } json)
        {
            return new BudgetEndAnswer(BudgetOutcomes.Person, NoAnswerReason, Failure: error ?? NoAnswerReason);
        }

        IReadOnlyList<BudgetSubtask>? subtasks = json.TryGetProperty("subtasks", out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object).Select(t => new BudgetSubtask(Text(t, "title"), Text(t, "body"),
                [.. Items(t, "files").Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!)],
                [.. Items(t, "after").Where(n => n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out _)).Select(n => n.GetInt32())]))]
            : null;
        return new BudgetEndAnswer(Text(json, "outcome"), Text(json, "reason"), NullIfEmpty(Text(json, "title")), NullIfEmpty(Text(json, "body")), subtasks);
    }

    private static IEnumerable<JsonElement> Items(JsonElement json, string name) =>
        json.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private const string SignalSchema = """
        {"type":"object","additionalProperties":false,
         "required":["outcome","reason","note"],
         "properties":{
           "outcome":{"type":"string","enum":["park","attempt","leave"]},
           "reason":{"type":"string","description":"why this outcome, in one or two sentences a person can check"},
           "note":{"type":["string","null"],"description":"for attempt: what the next attempt must do differently, concretely"}}}
        """;

    private const string SignalPrompt = """
        You are the pool master of Autopilot. Nobody is watching. A task is running, and the pool's self-check, which is
        plain code, found a sign that it is stuck. Read the facts, and the code if you need to. Choose once:
        - park: stop the task's run and leave it to a person. Choose it when another round would repeat the same
          result, for example the agent says it cannot do what the finding asks, or lacks a tool or a permission.
        - attempt: let the task go on and give its next attempt a note. Choose it only when you can say exactly what
          the next attempt must do differently; write that in the note, and name the file and the finding.
        - leave: the sign is harmless and the task is making progress. Say why.
        Always choose park when the task needs a secret, money, a step that cannot be undone, or a decision about
        security design, and when you are not sure. You cannot merge, close or delete anything.
        Code checks your answer and leaves the task to a person when the answer does not hold.
        """;

    public async Task<SignalAnswer> DecideSignalAsync(SignalQuestion question, CancellationToken ct)
    {
        var prompt = new StringBuilder()
            .AppendLine("Task " + question.WorkItemId + ": " + question.Title)
            .AppendLine()
            .AppendLine("Task text:").AppendLine(question.TaskText)
            .AppendLine()
            .AppendLine("Signal: " + question.Kind)
            .AppendLine("Facts:");
        foreach (var fact in question.Facts)
        {
            prompt.AppendLine("- " + fact);
        }

        prompt.AppendLine().AppendLine("Evidence files:");
        foreach (var file in question.Evidence)
        {
            prompt.AppendLine("- " + file);
        }

        prompt.AppendLine().AppendLine("Project rules:").AppendLine(string.IsNullOrWhiteSpace(rules) ? "(none given)" : rules);
        var (result, error) = await RunAsync(SignalPrompt, prompt.ToString(), SignalSchema, "signal-" + question.WorkItemId, question.WorkItemId, ct).ConfigureAwait(false);
        return result is { } json
            ? new SignalAnswer(Text(json, "outcome"), Text(json, "reason"), NullIfEmpty(Text(json, "note")))
            : new SignalAnswer(SignalOutcomes.Leave, NoAnswerReason, Failure: error ?? NoAnswerReason);
    }

    public async Task<LinkProposal> ProposeLinksAsync(IReadOnlyList<LinkPlanTask> tasks, CancellationToken ct)
    {
        var prompt = Prompts.PromptLibrary.LinkPlannerPrompt(tasks, DependencyLinks.OverlappingPairs(tasks), rules);
        var (result, error) = await RunAsync(Prompts.PromptLibrary.LinkPlannerSystemPrompt(), prompt, Prompts.PromptLibrary.LinkPlannerSchema(),
            "links", tasks.Count > 0 ? tasks[0].Id : "links", ct, maxToolCalls: 20, noWorktree: true).ConfigureAwait(false);
        if (result is not { } json || !json.TryGetProperty("links", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return new LinkProposal([], error ?? NoAnswerReason);
        }

        return new LinkProposal([.. list.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.Object)
            .Select(l => new ProposedLink(Text(l, "task"), Text(l, "dependsOn"), Text(l, "reason")))]);
    }

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;

    private static int Number(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;

    private const string AnswerPrompt = """
        You are the pool master of Autopilot. Nobody is watching. A task waits on a question. Choose the answer
        that is safest and easiest to undo, using the project rules and the task text. If the question lists
        options and a recommendation, prefer the recommendation unless it breaks a rule, and answer by setting
        option to the number of one listed option; a number outside the list counts as no answer.
        Set decide to false when you cannot answer from what you were given. Classify the question into one
        category; use "other" when none fits, which is the usual case: pick another category only when the
        decision itself is about it. A word in the text, or a mention of a config option, is not enough.
        Set reversible to false when the answer cannot be undone cheaply.
        Never invent facts about secrets, money, stored data or public contracts.
        """;

    private const string FailurePrompt = """
        You are the pool master of Autopilot. A task run failed. Classify the failure:
        - infrastructure: no network, a missing tool such as az or git, a usage or subscription limit, a full disk.
        - task: the agent could not do this task (tests fail, wrong approach, gate rejected it). Give notes for a second attempt.
        - autopilot-defect: Autopilot itself misbehaved (a crash with a stack trace in Autopilot code, a broken state, bad output format). Give a short bug title.
        Base the answer on the log excerpt. When unsure between task and autopilot-defect, answer task.
        """;

    private static string OptionsBlock(MasterQuestion question)
    {
        if (question.Options is not { Count: > 0 } options)
        {
            return string.Empty;
        }

        var text = new StringBuilder("Options (answer with the number of exactly one of them in \"option\"; any other number is no answer):\n");
        for (var i = 0; i < options.Count; i++)
        {
            text.Append(i + 1).Append(". ").Append(options[i].ReplaceLineEndings(" ")).Append('\n');
        }

        if (question.Recommended is { } r && r >= 1 && r <= options.Count)
        {
            text.Append("Recommended (the safe default): option ").Append(r).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>What a master run that failed or gave no structured answer says.</summary>
    public const string NoAnswerReason = "The master run failed or gave no structured answer.";

    public async Task<MasterAnswer> DecideAsync(MasterQuestion question, CancellationToken ct)
    {
        var prompt = new StringBuilder()
            .AppendLine("Task " + question.WorkItemId + ": " + question.Title)
            .AppendLine()
            .AppendLine("Task text:").AppendLine(question.TaskText)
            .AppendLine()
            .AppendLine("Question:").AppendLine(question.Question)
            .AppendLine()
            .Append(OptionsBlock(question))
            .AppendLine()
            .AppendLine("Project rules:").AppendLine(string.IsNullOrWhiteSpace(rules) ? "(none given)" : rules)
            .ToString();
        var (result, error) = await RunAsync(question.ByRule ? ByRulePrompt : AnswerPrompt, prompt, question.ByRule ? ByRuleSchema : AnswerSchema,
            "answer-" + question.WorkItemId, question.WorkItemId, ct).ConfigureAwait(false);
        if (result is not { } json)
        {
            return new MasterAnswer(false, null, string.Empty, NoAnswerReason, PoolCategories.Other, false, error, NoAnswer: true);
        }

        return new MasterAnswer(
            Bool(json, "decide"),
            json.TryGetProperty("option", out var option) && option.ValueKind == JsonValueKind.Number ? option.GetInt32() : null,
            Text(json, "answer"),
            Text(json, "reason"),
            Text(json, "category") is { Length: > 0 } category ? category : PoolCategories.Other,
            Bool(json, "reversible"),
            Rule: NullIfEmpty(Text(json, "rule")),
            Adr: Bool(json, "adr"));
    }

    public async Task<FailureVerdict> ClassifyFailureAsync(FailureInfo failure, CancellationToken ct)
    {
        var prompt = new StringBuilder()
            .AppendLine($"Task {failure.WorkItemId}: {failure.Title}")
            .AppendLine($"Outcome: {failure.Outcome}")
            .AppendLine("Message: " + failure.Message)
            .AppendLine()
            .AppendLine("Log excerpt:").AppendLine(failure.LogExcerpt ?? "(none)")
            .ToString();
        var (result, error) = await RunAsync(FailurePrompt, prompt, FailureSchema, "failure-" + failure.WorkItemId, failure.WorkItemId, ct).ConfigureAwait(false);
        if (Evals.InfrastructureErrors.Classify(error) is not null)
        {
            // The master itself hit the usage limit or lost its sign-in: the pool pauses on that error, the task is not blamed.
            return new FailureVerdict(FailureKind.Infrastructure, string.Empty, error!, null);
        }

        if (result is not { } json)
        {
            // A master that gave no answer says nothing about the task, so the task is not blamed for it.
            return new FailureVerdict(FailureKind.Helper, string.Empty, string.IsNullOrWhiteSpace(error) ? NoAnswerReason : $"{NoAnswerReason} {error}", null);
        }

        var kind = Text(json, "kind") switch
        {
            "infrastructure" => FailureKind.Infrastructure,
            "autopilot-defect" => FailureKind.AutopilotDefect,
            _ => FailureKind.Task,
        };
        return new FailureVerdict(kind, Text(json, "notes"), Text(json, "reason"), json.TryGetProperty("bugTitle", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null);
    }

    private async Task<(JsonElement? Output, string? Error)> RunAsync(string system, string prompt, string schema, string name, string taskId, CancellationToken ct, int maxToolCalls = 12, bool noWorktree = false, string? commit = null)
    {
        var folder = Path.Combine(runFolder, $"{TimeProvider.System.GetUtcNow().UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}-{name}");
        Directory.CreateDirectory(folder);
        var role = new RoleConfig { Model = config.Model, MaxToolCalls = maxToolCalls, AllowedTools = ["Read", "Grep", "Glob"] };

        // With an integration branch the master reads that branch (the code earlier pool tasks added), in its own
        // worktree outside the project. Without one it reads the project folder as before.
        string? worktree = null;
        if (!noWorktree && commit is not null && git is not null && worktreeRoot is not null)
        {
            // The done check reads the commit the proof checks, not the project folder or an older local branch.
            worktree = Path.Combine(worktreeRoot, WorktreeNamePrefix + Guid.NewGuid().ToString("N")[..8]);
            await git.AddDetachedWorktreeAsync(worktree, commit, ct).ConfigureAwait(false);
        }
        else if (!noWorktree && git is not null && worktreeRoot is not null && integrationBranch?.Invoke() is { } branch
            && await git.ResolveBranchAsync(branch, ct).ConfigureAwait(false) is { } resolved)
        {
            worktree = Path.Combine(worktreeRoot, WorktreeNamePrefix + Guid.NewGuid().ToString("N")[..8]);
            await git.AddDetachedWorktreeAsync(worktree, resolved.Commit, ct).ConfigureAwait(false);
        }

        try
        {
            // A master run belongs to the task it was asked about.
            var step = recorder?.Begin(taskId, Runs.AgentRunRoles.Master);
            AgentRunResult run;
            try
            {
                run = await runner.RunAsync(new AgentRunRequest(AgentRole.Triage, worktree ?? workingDirectory, system, prompt, role, [], schema, folder), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                step?.End(false, ex.Message);
                throw;
            }

            step?.End(run);
            return run.Succeeded ? (run.StructuredOutput, null) : (null, run.Error);
        }
        finally
        {
            if (worktree is not null && Directory.Exists(worktree))
            {
                await git!.RemoveWorktreeAsync(worktree).ConfigureAwait(false);
            }
        }
    }

    private static string Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static bool Bool(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
