using Autopilot.Core.Net;

namespace Autopilot.Core.Pipeline;

// ADR 0275: the links of a task are read by Autopilot's own code before triage, only on a site a person trusts.
public sealed partial class AutopilotPipeline
{
    // The line an importer wrote about where the task came from is not a link of the task.
    private static IReadOnlyList<Uri> LinksOf(WorkItem item) =>
        LinkReader.Extract(item.Title + "\n" + Autopilot.Core.Intake.ImportSourceLine.Remove(item.Body, item.Url));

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
            // A link that can never be read (http, credentials, another port, an IP address) is not asked about, only reported as not read.
            if (LinkReader.Refusal(link) is null && !sites.IsTrusted(link.IdnHost) && !sites.IsDeclined(item.Id, link.IdnHost))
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
        var opened = 0;
        foreach (var link in LinksOf(item))
        {
            // What goes into the prompt, the reason and the log never carries user info, which can hold a password.
            var shown = LinkReader.WithoutUserInfo(link);
            if (LinkReader.Refusal(link) is { } refused)
            {
                reads.Add(new LinkRead(shown, null, refused));
            }
            else if (!sites.IsTrusted(link.IdnHost))
            {
                reads.Add(new LinkRead(shown, null, $"{link.IdnHost} is not a trusted site (a person chose not to open it)"));
            }
            else if (opened == LinkReader.MaxLinksRead)
            {
                reads.Add(new LinkRead(shown, null, $"only {LinkReader.MaxLinksRead} links of one task are opened"));
            }
            else
            {
                opened++;
                var read = await reader.ReadAsync(link, sites.IsTrusted, ct).ConfigureAwait(false);
                Write($"{item.Id}: link {link.IdnHost}: {(read.Read ? "read" : "not read: " + read.Problem)}");
                reads.Add(read);
            }
        }

        return LinkTrust.Fit(reads);
    }
}
