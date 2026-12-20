using System.Net;
using System.Text;

namespace Autopilot.Core.Tasks;

/// <summary>
/// One answer to a triage question, the same text wherever a person gives it (the Inbox, <c>autopilot task answer</c>):
/// "Option B: ..." with an optional note. It is stored as a task comment that starts with
/// <see cref="EarlierAnswers.AnswerPrefix"/>, which is what the next triage reads as a local answer (issue 703).
/// </summary>
public static class TriageAnswer
{
    /// <summary>The label of option number <paramref name="number"/> (1-based): A, B, C ...</summary>
    public static string Letter(int number) => ((char)('A' + number - 1)).ToString();

    /// <summary>The answer text of option <paramref name="number"/> (1-based) of <paramref name="options"/>, followed by the note when there is one.</summary>
    public static string Compose(IReadOnlyList<string> options, int number, string? note)
    {
        if (number < 1 || number > options.Count)
        {
            throw new ArgumentException(options.Count == 0
                ? "The stored triage has no options to pick from. Give the answer as a note."
                : $"There is no option {number}. The options are 1 to {options.Count}.");
        }

        var extra = (note ?? string.Empty).Trim();
        var option = $"Option {Letter(number)}: {options[number - 1]}";
        return extra.Length == 0 ? option : option + "\n\n" + extra;
    }

    /// <summary>The body of the task comment that records the answer.</summary>
    public static string CommentBody(string answer) => EarlierAnswers.AnswerPrefix + "\n\n" + answer.Trim();

    /// <summary>The heading of the section a local task's text gets, so the next triage reads the answer and the old verdict goes stale.</summary>
    public const string SectionHeading = "## Answer from a person";

    /// <summary>
    /// Stores the answer on the task: always as a comment; on a task of the project itself also as a section of its text.
    /// The copy of a tracker item (<paramref name="trackerCopy"/>) only gets the comment: its text is the tracker's, and triage reads
    /// the comment as a local answer.
    /// </summary>
    public static void Record(LocalTaskService tasks, int number, string answer, string author, bool trackerCopy = false)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new ArgumentException("Write the answer first.");
        }

        var task = tasks.Get(number) ?? throw new Autopilot.Core.Workspace.WorkspaceException($"There is no task {number}.");
        var text = answer.Trim();
        tasks.Comment(number, CommentBody(text), author);
        if (!trackerCopy)
        {
            tasks.Update(number, null, task.Body.TrimEnd() + "\n\n" + SectionHeading + "\n\n" + text + "\n", author);
        }
    }

    /// <summary>The answer as the HTML a tracker comment takes (Azure DevOps).</summary>
    public static string TrackerHtml(string answer)
    {
        var html = new StringBuilder("<p><b>").Append(WebUtility.HtmlEncode(EarlierAnswers.AnswerPrefix)).Append("</b></p>");
        foreach (var paragraph in answer.Trim().Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            html.Append("<p>").Append(WebUtility.HtmlEncode(paragraph.Trim()).Replace("\n", "<br>", StringComparison.Ordinal)).Append("</p>");
        }

        return html.ToString();
    }
}
