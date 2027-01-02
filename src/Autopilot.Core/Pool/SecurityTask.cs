using Autopilot.Core.Gate;
using Autopilot.Core.Paths;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// The two rules for "this task is about security". <see cref="Is"/> is the wide one (ADR 0307): the label <c>security</c>, or a
/// word of security or authentication anywhere in the title or body. It is for the time before a change exists. <see cref="Signs"/>
/// judges a finished change by its subject (ADR 0345) and is for the hold before the merge only.
/// </summary>
internal static class SecurityTask
{
    private const int MaxPathsInReason = 5;

    public static bool IsLabelled(IReadOnlyList<string>? labels) =>
        labels?.Contains(AlreadyDoneClose.SecurityLabel, StringComparer.OrdinalIgnoreCase) == true;

    public static bool Is(string title, string body, IReadOnlyList<string>? labels) =>
        IsLabelled(labels) || MasterGuard.IsSecurityOrAuth(title + "\n" + body);

    /// <summary>
    /// What makes a finished change one about security, each sign with the place it was found in; null when there is none. The body
    /// is searched only when a source is missing (<see cref="SecuritySources.Missing"/>), so a gap never lets a task through that
    /// the wide rule holds, or when triage did not rate the task low or medium risk: triage is asked
    /// to rate a description that asks for a security change high, and one that only forbids it by its real risk. Without <paramref name="sources"/> everything is missing.
    /// </summary>
    public static string? Signs(WorkItem item, SecuritySources? sources)
    {
        var signs = new List<string>();
        void Word(string where, params IEnumerable<string> texts)
        {
            if (texts.Select(MasterGuard.SecurityWord).FirstOrDefault(w => w is not null) is { } word)
            {
                signs.Add($"the word \"{word}\" in {where}");
            }
        }

        void Paths(string what, IEnumerable<string> paths)
        {
            var found = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (found.Count > 0)
            {
                signs.Add($"{what}: {string.Join(", ", found.Take(MaxPathsInReason))}{(found.Count > MaxPathsInReason ? ", ..." : string.Empty)}");
            }
        }

        if (IsLabelled(item.Labels))
        {
            signs.Add($"the label \"{AlreadyDoneClose.SecurityLabel}\"");
        }

        Word("the title", item.Title);
        if (sources is not null)
        {
            Word("the question of triage", sources.Questions);
            Word("the answer", sources.Answers);

            // "!src/Auth/**" takes a path out of the scope: the task does not write there.
            Paths("a declared write path on a risk path", sources.WritePaths.Where(p => !p.TrimStart().StartsWith('!') && MasterGuard.TouchesRiskPath([p], sources.RiskPaths)));
            Paths("a changed file on a risk path", sources.ChangedFiles.Where(f => GlobMatcher.IsMatch(f, sources.RiskPaths)));
            Paths("a changed file that holds secrets", sources.ChangedFiles.Where(MasterGuard.IsSecretPath));
        }

        if (signs.Count == 0)
        {
            var missing = sources is null ? "nothing else about the task was given" : sources.Missing;
            if (missing is not null)
            {
                Word($"the text of the task, searched because {missing}", item.Body);
            }
            else if (sources!.Risk is not (RiskLevel.Low or RiskLevel.Medium))
            {
                Word("the description of a high-risk task", item.Body);
            }
        }

        return signs.Count == 0 ? null : string.Join("; ", signs);
    }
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

        // A published change has files: an empty list says that they are not known.
        var files = AutoMergeRules.PathsOf(changes ?? []);
        if (files.Count == 0)
        {
            missing ??= "the list of changed files is not known";
        }

        return new SecuritySources(
            [.. questions.Select(q => q.Question)],
            [.. questions.Select(q => q.Answer).OfType<string>(), .. local, .. AnswerSections(item.Body)],
            [.. PoolTaskHints.PathsFrom(item.Body), .. triage.WritePaths ?? [], .. triage.TaskPaths ?? []],
            files,
            riskPaths,
            triage.Risk,
            missing);
    }

    // The history pairs one answer with a question; a second answer is only in the text. An answer may have headings of its own, so
    // a section ends with the text. The Spec section and the notes of the pool stand after it and are no answer.
    private static IEnumerable<string> AnswerSections(string body) =>
        Spec.SpecSection.Strip(body.Split(PoolNotesWorkItemSource.Marker, 2)[0])
            .Split(TriageAnswer.SectionHeading)
            .Skip(1)
            .Select(section => section.Split(PipelinePoolTasks.NextAttemptNotePrefix, 2)[0]);

    private static bool HasMasterAnswer(string body) => body.Split('\n').Any(line =>
        line.StartsWith(MasterGuard.AssumedPrefix, StringComparison.Ordinal)
        || (line.StartsWith(PoolStateStore.AnswerNotePrefix, StringComparison.Ordinal) && line.Contains("(pool master)", StringComparison.Ordinal)));
}
