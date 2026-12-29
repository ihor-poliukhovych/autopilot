using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

public sealed partial class TaskOperations
{
    /// <summary>
    /// Saves the answer, puts the task in the pool and starts its triage again. When another triage is running the
    /// answer and the pool entry are still kept and <see cref="AnswerContinueView.Note"/> says to triage it next.
    /// </summary>
    public async Task<AnswerContinueView> AnswerAndContinueAsync(ProjectScope scope, int number, string answer, CancellationToken ct, int? option = null, bool postToTracker = false, string? host = null)
    {
        await ApplyLinkTrustAsync(scope, number, option, answer, host, ct).ConfigureAwait(false);
        if (TrackerCopies(scope) is { } copies)
        {
            return await AnswerTrackerAsync(scope, copies, number, answer, postToTracker, ct).ConfigureAwait(false);
        }

        // The option and its follow-up title are worked out before anything is recorded, so a failure leaves no half-applied answer.
        (string Text, string Action, string? Project)? chosen = option is { } picked
            ? await PickedActionAsync(scope, number, picked, ct).ConfigureAwait(false)
            : null;
        var followUpTitle = chosen is { } c && c.Action == OptionAction.CloseAndFollowUp ? FollowUpTitle(c.Text) : null;
        if (followUpTitle is { Length: 0 })
        {
            throw new ArgumentException("The option text is empty, so it cannot become a follow-up title.");
        }

        Answer(scope, number, answer);
        var id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // A person puts the task back: an old park goes, and what the re-check remembered about it goes with it.
        new PoolStateStore(scope.Workspace, scope.Project.Key).Unpark(id);
        if (chosen is { } ended && OptionAction.Ends(ended.Action))
        {
            var chosenText = ended;
            // The option ends the task (D-069): close it, take it out of the pool and do not triage it again.
            var tasks = Local(scope);
            if (chosenText.Action == OptionAction.CloseAndFollowUp)
            {
                // An option that names a related project proposes the task for that project; otherwise it is a task for a person here.
                if (!TryAddRelatedFollowUp(scope, number, chosenText.Text, followUpTitle!, chosenText.Project))
                {
                    var followUpBody = $"Follow-up of task #{number}: {chosenText.Text}";
                    // The answer on this task does not count for the follow-up (ADR 0312).
                    var source = tasks.Get(number);
                    if (Autopilot.Core.Intake.SourceTaskCreator.ActiveFor(tasks) is { } http)
                    {
                        // ADR 0261: the follow-up is created in the task source, or refused with its address (the answer is already recorded).
                        if (Autopilot.Core.Tasks.DerivedSecurityLabel.SourceRefusal(source) is { } refusal)
                        {
                            throw new Autopilot.Core.Workspace.WorkspaceException(refusal);
                        }

                        await Autopilot.Core.Intake.SourceTaskCreator.CreateAsync(http, Autopilot.Core.Intake.SourceTaskCreator.NewTask(
                            followUpTitle!, followUpBody, Autopilot.Core.Intake.SourceTaskCreator.ParentOf(tasks.Get(number)), "Follow-up of an answered task."), ct).ConfigureAwait(false);
                    }
                    else
                    {
                        tasks.Add(followUpTitle!, followUpBody, Autopilot.Core.Tasks.DerivedSecurityLabel.For(source?.Labels, [OptionAction.PersonLabel]), Author());
                    }
                }
            }

            tasks.Close(number, Author());
            scope.Pool.Remove(id);
            return new AnswerContinueView(await DetailAsync(scope, number, ct).ConfigureAwait(false), false, null, null);
        }

        scope.Pool.Add(id);
        JobRecord? job = null;
        string? note = null;
        try { job = StartTriage(scope, id); }
        catch (ConflictException e) { note = e.Message; }
        return new AnswerContinueView(await DetailAsync(scope, number, ct).ConfigureAwait(false), true, job, note);
    }

    /// <summary>
    /// ADR 0275: the answer of a person to the question "Do you trust this site?". Yes saves the host as trusted; No remembers the
    /// refusal for this task only, so another task with a link to the host asks again. Only this answer and the Settings page write the list.
    /// <paramref name="host"/> is the site the page showed to the person: a yes needs it, and it must be the site the question asks about.
    /// </summary>
    internal static async Task ApplyLinkTrustAsync(ProjectScope scope, int number, int? option, string? answer, string? host, CancellationToken ct)
    {
        var id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(answer)
            || await scope.Triage.LoadRecordAsync(id, ct).ConfigureAwait(false) is not { } record
            || record.Result.Label != Autopilot.Core.TriageLabel.NeedsHuman
            || Autopilot.Core.Net.LinkTrust.HostOf(record.Result.Topic, record.Result.Reason) is not { } asked)
        {
            return;
        }

        // The routes that only save an answer send no option number: the text must then be the exact option.
        var picked = option;
        if (picked is null && OptionOfAnswer(answer) is { } typed
            && (typed != Autopilot.Core.Net.LinkTrust.YesOption || Autopilot.Core.Net.LinkTrust.IsOption(answer, record.Result.Options, typed)))
        {
            picked = typed;
        }

        var yes = picked == Autopilot.Core.Net.LinkTrust.YesOption;
        if (!yes && picked != Autopilot.Core.Net.LinkTrust.NoOption)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(host) ? yes : Autopilot.Core.Net.TrustedSiteStore.Normalize(host) != asked)
        {
            throw new ConflictException(string.IsNullOrWhiteSpace(host)
                ? $"Nothing was saved: the answer does not say which site you saw. The question asks about {asked}. Reload the Inbox and pick the option there, or add the site in Settings."
                : $"Nothing was saved: the question now asks about {asked}, not {host.Trim()}. Reload the page and answer the new question.");
        }

        var sites = new Autopilot.Core.Net.TrustedSiteStore(scope.Workspace, scope.Project.Key);
        if (yes)
        {
            sites.Add(asked);
        }
        else
        {
            sites.Decline(id, asked);
        }
    }

    /// <summary>
    /// The option number a saved answer chose ("Option A: ..." is 1), or null when the text does not start that way: the letter
    /// must be followed by a colon or end the line.
    /// </summary>
    internal static int? OptionOfAnswer(string? answer)
    {
        var text = (answer ?? string.Empty).Trim();
        if (text.Length < 8 || !text.StartsWith("Option ", StringComparison.OrdinalIgnoreCase) || !char.IsAsciiLetter(text[7])
            || (text.Length > 8 && text[8] is not (':' or '\r' or '\n')))
        {
            return null;
        }

        return char.ToUpperInvariant(text[7]) - 'A' + 1;
    }

    /// <summary>
    /// Creates the follow-up as a task of the related project <paramref name="project"/> (a line names the original task).
    /// False when the option names no project, the project is not in this project's <c>related</c> list, or it keeps its tasks in a tracker.
    /// </summary>
    private static bool TryAddRelatedFollowUp(ProjectScope scope, int number, string text, string title, string? project)
    {
        if (string.IsNullOrWhiteSpace(project)
            || !scope.Settings.Read().Config.Related.Any(r => string.Equals(r.Project, project, StringComparison.Ordinal))
            || new ProjectRegistry(scope.Workspace).Get(project) is not { TaskSource: ProjectRegistry.LocalSource } target)
        {
            return false;
        }

        new LocalTaskService(scope.Workspace, target.Key).Add(
            title, $"Proposed by task #{number} of project {scope.Project.Key}: {text}",
            Autopilot.Core.Tasks.DerivedSecurityLabel.For(Local(scope).Get(number)?.Labels, null), Author());
        return true;
    }

    private const int FollowUpTitleMax = 100;

    /// <summary>The first sentence of an option text, cut at a word to at most 100 characters, with an ellipsis only when cut.</summary>
    internal static string FollowUpTitle(string text)
    {
        var line = text.Trim();
        var end = line.IndexOfAny(['\r', '\n']);
        if (end >= 0)
        {
            line = line[..end];
        }

        for (var i = 0; i < line.Length - 1; i++)
        {
            if ((line[i] is '.' or '!' or '?') && char.IsWhiteSpace(line[i + 1]))
            {
                line = line[..(i + 1)];
                break;
            }
        }

        line = line.Trim();
        if (line.Length <= FollowUpTitleMax)
        {
            return line;
        }

        var room = FollowUpTitleMax - 1;
        var space = line.LastIndexOf(' ', room);
        var cut = space > 0 ? line[..space] : line[..room];
        return cut.TrimEnd(',', ';', ':', ' ') + "…";
    }

    /// <summary>The text, action and related project (null for none) of option <paramref name="number1"/> (1-based) of the task's stored question, or null.</summary>
    private static async Task<(string Text, string Action, string? Project)?> PickedActionAsync(ProjectScope scope, int number, int number1, CancellationToken ct)
    {
        var task = Local(scope).Get(number);
        var summary = task is null ? null : await WorkItemListService.SummarizeAsync(scope.Triage, LocalTaskWorkItemSource.ToItem(task), ct).ConfigureAwait(false);
        // The answer was just saved, so the stored triage is stale; the options it offered are still the ones the person saw.
        if (summary is not { Label: "needs-human" })
        {
            return null;
        }

        var q = TriageQuestion.Resolve(summary.Reason, summary.Options, summary.Recommended);
        return number1 >= 1 && number1 <= q.Options.Count ? (q.Options[number1 - 1], OptionAction.For(summary.OptionActions, number1 - 1), ProjectOf(summary.OptionProjects, number1 - 1)) : null;
    }

    private static string? ProjectOf(IReadOnlyList<string>? projects, int index) =>
        projects is not null && index >= 0 && index < projects.Count && projects[index].Length > 0 ? projects[index] : null;

    /// <summary>The last answer a person gave on the task (the section <see cref="Answer"/> appends), or null.</summary>
    private static string? AnswerOf(ProjectScope scope, string id)
    {
        if (scope.LocalTasks is not { } tasks || !LocalTaskService.TryParseNumber(id, out var number) || tasks.Get(number) is not { } task)
        {
            return null;
        }

        var at = task.Body.LastIndexOf(AnswerHeading, StringComparison.Ordinal);
        return at < 0 ? null : task.Body[(at + AnswerHeading.Length)..].Trim();
    }

    /// <summary>
    /// Stores a person's answer on the task: as a comment, and as a section of the text so that the next
    /// triage reads it (the changed text also marks the old triage stale).
    /// </summary>
    public void Answer(ProjectScope scope, int number, string answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new ArgumentException("Write the answer first.");
        }

        var tasks = Local(scope);
        _ = tasks.Get(number) ?? throw new NotFoundException($"There is no task {number}.");
        TriageAnswer.Record(tasks, number, answer, Author());
    }

    internal static void RequireIdle(ProjectScope scope)
    {
        if (scope.Lock.Holder(scope.Project.Key) is { } held)
        {
            throw new ConflictException($"A run is already active in this project ({held.Owner}, process {held.Pid}). Wait for it to end.");
        }
    }

    private static LocalTaskService Local(ProjectScope scope) =>
        scope.LocalTasks ?? throw new ConflictException(scope.LegacyTaskFiles
            ? "This project still has task files. Run 'autopilot task import-files' to move them into the workspace."
            : "The tasks of this project live in its tracker; change them there.");

    private static string Author() => LocalTaskService.DefaultAuthor();
}
