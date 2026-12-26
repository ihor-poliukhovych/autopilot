using Autopilot.Core.Net;

namespace Autopilot.Core.Pipeline;

// ADR 0275: the links of a task are read by Autopilot's own code before triage, only on a site a person trusts.
public sealed partial class AutopilotPipeline
{
    private static IReadOnlyList<Uri> LinksOf(WorkItem item) => LinkReader.Extract(item.Title + "\n" + item.Body);

    /// <summary>
    /// The question for the first host of the task's links that is neither trusted nor declined for this task, or null. One question
    /// per host, whatever the number of links to it; nothing is opened before the person answers.
    /// </summary>
    private Task<TriageResult?> AskAboutLinksAsync(WorkItem item, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (options.TrustedSites is not { } sites)
        {
            return Task.FromResult<TriageResult?>(null);
        }

        foreach (var link in LinksOf(item))
        {
            // A host that cannot be stored (an IP address, an underscore) can never be trusted: it is not asked about, only reported as not read.
            if (TrustedSiteStore.Normalize(link.IdnHost) is not null && !sites.IsTrusted(link.IdnHost) && !sites.IsDeclined(item.Id, link.IdnHost))
            {
                return Task.FromResult<TriageResult?>(LinkTrust.Question(link.IdnHost.ToLowerInvariant(), link, item));
            }
        }

        return Task.FromResult<TriageResult?>(null);
    }

    /// <summary>What became of each link of the task: its text, or why it was not read. Empty for a task without links.</summary>
    private async Task<IReadOnlyList<LinkRead>> ReadTrustedLinksAsync(WorkItem item, CancellationToken ct)
    {
        if (options.TrustedSites is not { } sites)
        {
            return [];
        }

        var reads = new List<LinkRead>();
        var reader = options.LinkReader ?? new LinkReader();
        foreach (var link in LinksOf(item))
        {
            if (!sites.IsTrusted(link.IdnHost))
            {
                reads.Add(new LinkRead(link, null, TrustedSiteStore.Normalize(link.IdnHost) is null
                    ? $"{link.IdnHost} is not a host name that can be trusted"
                    : $"{link.IdnHost} is not a trusted site (a person chose not to open it)"));
                continue;
            }

            var read = await reader.ReadAsync(link, sites.IsTrusted, ct).ConfigureAwait(false);
            Write($"{item.Id}: link {link.IdnHost}: {(read.Read ? "read" : "not read: " + read.Problem)}");
            reads.Add(read);
        }

        return reads;
    }
}
