using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Sync;

namespace Autopilot.AzureDevOps;

/// <summary>
/// The Azure DevOps side of <c>sync.writeBack</c> (ADR 0073): one comment, one tag and one state on the work item whose
/// number is the task's external id. It only calls <see cref="IAzureDevOpsWriteback"/>, so every write reads first and a
/// repeated call changes nothing: the comment carries the reference line <c>ref:event:&lt;key&gt;</c>.
/// </summary>
public sealed partial class AzureDevOpsWriteBackConnector(IAzureDevOpsWriteback writeback) : ITrackerWriteBackConnector
{
    /// <summary>How much of the idempotency key the reference line shows.</summary>
    public const int ReferenceLength = 16;

    public string Name => AzureDevOpsModule.TypeName;

    public async Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!AzureDevOpsWorkItemSource.TryParseId(action.ExternalId, out var id))
        {
            throw new AzureDevOpsException($"The external id \"{action.ExternalId}\" is not an Azure DevOps work item number.", HttpStatusCode.BadRequest);
        }

        var said = new List<string>();
        void Add(WriteBackResult result)
        {
            said.AddRange(result.Changed);
            said.AddRange(result.Unchanged);
        }

        // The comment goes first: it is what a person reads, and a tag or state that fails afterwards is tried again
        // without a second comment.
        if (action.Comment is { Length: > 0 } comment)
        {
            var key = action.Key.Length <= ReferenceLength ? action.Key : action.Key[..ReferenceLength];
            Add(await writeback.PostCommentAsync(id, new AutopilotComment(CommentKind.Event, ToHtml(comment), key, action.Signed), ct).ConfigureAwait(false));
        }

        if (action.Tag is { Length: > 0 } tag)
        {
            Add(await writeback.AddTagAsync(id, tag, ct).ConfigureAwait(false));
        }

        if (action.State is { Length: > 0 } state)
        {
            Add(await writeback.SetStateAsync(id, state, action.PastStates ?? [], ct).ConfigureAwait(false));
        }

        return said;
    }

    [GeneratedRegex(@"https://[^\s<>""]+")]
    private static partial Regex Link();

    /// <summary>Plain text as comment HTML: one paragraph per line, everything encoded, https addresses as links.</summary>
    public static string ToHtml(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var html = new StringBuilder();
        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                continue;
            }

            html.Append("<p>");
            var at = 0;
            foreach (Match match in Link().Matches(line))
            {
                var address = match.Value.TrimEnd('.', ',', ';', ')');
                html.Append(WebUtility.HtmlEncode(line[at..match.Index]));
                html.Append(CultureInfo.InvariantCulture, $"<a href=\"{WebUtility.HtmlEncode(address)}\">{WebUtility.HtmlEncode(address)}</a>");
                at = match.Index + address.Length;
            }

            html.Append(WebUtility.HtmlEncode(line[at..])).Append("</p>");
        }

        return html.ToString();
    }
}
