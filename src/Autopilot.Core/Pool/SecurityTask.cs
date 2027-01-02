using System.Text.RegularExpressions;
using Autopilot.Core.Gate;
using Autopilot.Core.Investigate;
using Autopilot.Core.Paths;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// The two rules for "this task is about security". <see cref="Is"/> is the wide one (ADR 0307): the label <c>security</c>, or a
/// word of security or authentication anywhere in the title or body. It is for the time before a change exists. <see cref="Signs"/>
/// judges a finished change by its subject (ADR 0345) and is for the hold before the merge only.
/// </summary>
internal static partial class SecurityTask
{
    private const int MaxPathsInReason = 5;
    private const int MaxCodeLength = 200;

    public static bool IsLabelled(IReadOnlyList<string>? labels) =>
        labels?.Contains(AlreadyDoneClose.SecurityLabel, StringComparer.OrdinalIgnoreCase) == true;

    public static bool Is(string title, string body, IReadOnlyList<string>? labels) =>
        IsLabelled(labels) || MasterGuard.IsSecurityOrAuth(title + "\n" + body);

    /// <summary>
    /// What makes a finished change one about security, each sign with the place it was found in; null when there is none. A word in
    /// the body alone is no sign, because it can be a prohibition. It counts when something else gives it weight: a source is
    /// missing (<see cref="SecuritySources.Missing"/>; without <paramref name="sources"/> everything is), triage rated the task high
    /// risk or rated it without the rule of this hold, or a changed file is named after security. Paths and words come from the task
    /// and the change, and the text goes into a pull request, so each stands in a code span (<see cref="Code"/>).
    /// </summary>
    public static string? Signs(WorkItem item, SecuritySources? sources)
    {
        var signs = new List<string>();
        void Word(string where, params IEnumerable<string> texts)
        {
            if (texts.Select(MasterGuard.SecurityWord).FirstOrDefault(w => w is not null) is { } word)
            {
                signs.Add($"the word {Code(word)} in {where}");
            }
        }

        void Paths(string what, IEnumerable<string> paths)
        {
            var found = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (found.Count > 0)
            {
                signs.Add($"{what}: {string.Join(", ", found.Take(MaxPathsInReason).Select(Code))}{(found.Count > MaxPathsInReason ? ", ..." : string.Empty)}");
            }
        }

        if (IsLabelled(item.Labels))
        {
            signs.Add($"the label {Code(AlreadyDoneClose.SecurityLabel)}");
        }

        Word("the title", item.Title);
        if (sources is not null)
        {
            Word("the question of triage", sources.Questions);
            Word("the answer", sources.Answers);

            // "!src/Auth/**" takes a path out of the scope: the task does not write there.
            Paths("a declared write path on a risk path", sources.WritePaths.Where(p => !p.TrimStart().StartsWith('!') && MasterGuard.TouchesRiskPath([p], sources.RiskPaths)));
            // The gate refuses such a change itself (paths.risk), so this is only a second wall.
            Paths("a changed file on a risk path", sources.ChangedFiles.Where(f => GlobMatcher.IsMatch(f, sources.RiskPaths)));
            Paths("a changed file that holds secrets", sources.ChangedFiles.Where(MasterGuard.IsSecretPath));
        }

        if (signs.Count == 0 && MasterGuard.SecurityWord(item.Body) is { } inBody)
        {
            if (sources is null || sources.Missing is not null)
            {
                Word($"the text of the task, searched because {sources?.Missing ?? "nothing else about the task was given"}", item.Body);
            }
            else if (sources.Risk is not (RiskLevel.Low or RiskLevel.Medium))
            {
                Word("the description of a high-risk task", item.Body);
            }
            else if (!sources.RatedForHold)
            {
                Word("the text of the task, searched because its risk was rated without the rule of this hold", item.Body);
            }
            else
            {
                Paths($"the word {Code(inBody)} in the text of the task and a changed file named after security", sources.ChangedFiles.Where(IsNamedAfterSecurity));
            }
        }

        return signs.Count == 0 ? null : string.Join("; ", signs);
    }

    /// <summary>
    /// True when the name of the file or of one of its folders has a listed word as a word of its own: names are split where the
    /// case changes, at digits and at separators, so <c>JwtValidator.cs</c> and <c>SignIn.cs</c> count and <c>Author</c> does not.
    /// </summary>
    internal static bool IsNamedAfterSecurity(string path) => path.Split('/').Any(name =>
    {
        // The whole name too: "OpenId" and "OAuth" are one word of the list, but two by their case.
        var whole = Separators().Replace(name, "-");
        var split = WordStarts().Replace(whole, "-");
        return MasterGuard.IsSecurityOrAuth(whole) || MasterGuard.IsSecurityOrAuth(split)
            || MasterGuard.IsSecurityOrAuth(split.Replace("open-id", "openid", StringComparison.OrdinalIgnoreCase));
    });

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Separators();

    [GeneratedRegex(@"(?<=[\p{Ll}\p{N}])(?=\p{Lu})|(?<=\p{Lu})(?=\p{Lu}\p{Ll})|(?<=\p{L})(?=\p{N})", RegexOptions.CultureInvariant)]
    private static partial Regex WordStarts();

    /// <summary>
    /// The text as one markdown code span, in which a mention, a link and HTML stay plain text. Nothing in it can end the span or
    /// the line: a backtick becomes an apostrophe, and control and direction characters become a space.
    /// </summary>
    internal static string Code(string text)
    {
        var clean = Unsafe().Replace(text, " ").Replace('`', '\'').Trim();
        return clean.Length == 0 ? "(no name)" : $"`{(clean.Length > MaxCodeLength ? clean[..MaxCodeLength] + "..." : clean)}`";
    }

    [GeneratedRegex(@"[\p{C}\p{Z}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Unsafe();
}

/// <summary>
/// What the hold before the merge judges a task by besides its title and label (ADR 0345). <see cref="Missing"/> says which
/// source could not be read or holds nothing; the body is then searched as well.
/// </summary>
internal sealed record SecuritySources(
    IReadOnlyList<string> Questions,
    IReadOnlyList<string> Answers,
    IReadOnlyList<string> WritePaths,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> RiskPaths,
    RiskLevel Risk,
    bool RatedForHold,
    string? Missing)
{
    /// <summary>Reads the sources of a finished change. A read that fails is a missing source, never an error of the gate step.</summary>
    public static SecuritySources Read(
        WorkItem item,
        Func<string, IReadOnlyList<TaskQuestion>>? earlierQuestions,
        Func<string, IReadOnlyList<string>>? localAnswers,
        TriageResult triage,
        IReadOnlyList<FileChange>? changes,
        IReadOnlyList<string> riskPaths)
    {
        string? missing = null;
        IReadOnlyList<T> Get<T>(Func<string, IReadOnlyList<T>>? read, string what)
        {
            try
            {
                return read?.Invoke(item.Id) ?? [];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                missing ??= what + " could not be read";
                return [];
            }
        }

        var questions = Get(earlierQuestions, "the questions of triage");
        // A comment that is no answer was never searched for words, and it is none of the sources.
        var local = Get(localAnswers, "the answers to triage").Where(a => a.StartsWith(EarlierAnswers.AnswerPrefix, StringComparison.Ordinal));
        if (EarlierAnswers.Answered(questions).Count == 0)
        {
            missing ??= "no answered question of triage is stored";
        }
        else if (HasMasterAnswer(item.Body))
        {
            // The master writes its answer into the text only, so the history has a question without the answer it got.
            missing ??= "the pool master answered a question too";
        }

        List<string> answers = [.. questions.Select(q => q.Answer).OfType<string>()];
        // A published change has files: an empty list says that they are not known.
        var files = AutoMergeRules.PathsOf(changes ?? []);
        if (files.Count == 0)
        {
            missing ??= "the list of changed files is not known";
        }

        return new SecuritySources(
            [.. questions.Select(q => q.Question)],
            [.. answers, .. local, .. AnswerSections(item.Body, answers)],
            [.. PoolTaskHints.PathsFrom(item.Body), .. triage.WritePaths ?? [], .. triage.TaskPaths ?? []],
            files,
            riskPaths,
            triage.Risk,
            triage.RatedForHold,
            missing);
    }

    /// <summary>
    /// The answers in the text of the task. The history pairs one answer with a question, so a later one is only here. What Autopilot
    /// writes after an answer (the Spec section, the brief, its notes) is left out only when a stored answer shows where the answer
    /// ends; each stored answer explains one section. Any other section is searched whole, because an answer may hold such a heading itself.
    /// </summary>
    private static IEnumerable<string> AnswerSections(string body, IReadOnlyList<string> stored)
    {
        var left = stored.Select(Plain).ToList();
        foreach (var section in Plain(body).Split(TriageAnswer.SectionHeading).Skip(1).Select(Plain))
        {
            var known = left.FindIndex(answer => section.StartsWith(answer, StringComparison.Ordinal) && IsWrittenByAutopilot(section[answer.Length..]));
            if (known < 0)
            {
                yield return section;
            }
            else
            {
                left.RemoveAt(known);
            }
        }

        static string Plain(string text) => text.ReplaceLineEndings("\n").Trim();
    }

    private static bool IsWrittenByAutopilot(string rest)
    {
        var text = rest.Split(PoolNotesWorkItemSource.Marker, 2)[0];
        text = Spec.SpecSection.Strip(InvestigationStore.StripBrief(text)).TrimStart();
        return text.Length == 0 || (rest[0] == '\n' && text.StartsWith(PipelinePoolTasks.NextAttemptNotePrefix, StringComparison.Ordinal));
    }

    private static bool HasMasterAnswer(string body) => body.Split('\n').Any(line =>
        line.StartsWith(MasterGuard.AssumedPrefix, StringComparison.Ordinal)
        || (line.StartsWith(PoolStateStore.AnswerNotePrefix, StringComparison.Ordinal) && line.Contains("(pool master)", StringComparison.Ordinal)));
}
