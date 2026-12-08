using System.Security.Cryptography;
using System.Text;

namespace Autopilot.Core.Knowledge;

public enum KbProposalKind
{
    /// <summary>A new entry; <see cref="KbProposal.Content"/> is its text.</summary>
    NewEntry,

    /// <summary>A change of an entry; <see cref="KbProposal.Content"/> is a unified diff.</summary>
    ChangeEntry,

    /// <summary>The entry is possibly stale; <see cref="KbProposal.Content"/> is optional evidence.</summary>
    MarkStale,
}

public enum KbProposalStatus
{
    Pending,
    Accepted,
    Rejected,
}

/// <summary>Proposal counts of one keeper prompt version. The rate is accepted / (accepted + rejected), null when both are 0.</summary>
public sealed record KeeperVersionStats(string Version, int Accepted, int Rejected, int Pending)
{
    public double? Rate => Accepted + Rejected == 0 ? null : (double)Accepted / (Accepted + Rejected);
}

/// <summary>A suggested change to the knowledge base. It is data only and never touches a file.</summary>
public sealed record KbProposal
{
    public KbProposal(KbProposalKind kind, string targetPath, string content, IEnumerable<string> sourceTaskIds, string reason = "")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(sourceTaskIds);
        var ids = sourceTaskIds.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            throw new ArgumentException("A proposal needs at least one source task id.", nameof(sourceTaskIds));
        }

        if (kind != KbProposalKind.MarkStale && string.IsNullOrWhiteSpace(content))
        {
            throw new ArgumentException("A new entry or a change needs content.", nameof(content));
        }

        Kind = kind;
        TargetPath = targetPath.Trim();
        Content = content;
        SourceTaskIds = ids;
        Reason = reason ?? "";
    }

    public long Id { get; init; }

    public KbProposalKind Kind { get; }

    public string TargetPath { get; }

    /// <summary>Entry text (NewEntry), unified diff (ChangeEntry) or evidence (MarkStale).</summary>
    public string Content { get; }

    public IReadOnlyList<string> SourceTaskIds { get; }

    public string Reason { get; }

    public KbProposalStatus Status { get; init; } = KbProposalStatus.Pending;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? DecidedAt { get; init; }

    /// <summary>Why the proposal cannot be applied to the files as they are; empty when it can. Set when it is stored.</summary>
    public string RewriteReason { get; init; } = "";

    /// <summary>Version of the knowledge keeper prompt that made it; empty for a person's proposal or one stored before the column existed.</summary>
    public string KeeperPromptVersion { get; init; } = "";

    /// <summary>The commit of the target file the proposal was written against; empty when unknown (older proposals).</summary>
    public string BaseCommit { get; init; } = "";

    /// <summary>1 for a new proposal; goes up by one with every clean refresh.</summary>
    public int Revision { get; init; } = 1;

    /// <summary>True when the proposal was accepted through "Edit and accept".</summary>
    public bool Edited { get; init; }

    /// <summary>True when the proposal was stored as "needs a rewrite": it stays pending but has no Accept.</summary>
    public bool NeedsRewrite => RewriteReason.Length > 0;

    public string ContentHash => Hash(Content);

    /// <summary>Identifies a proposal by kind, target and content hash; source tasks and reason do not count.</summary>
    public string Fingerprint => $"{Kind}|{TargetPath.Replace('\\', '/').ToLowerInvariant()}|{ContentHash}";

    internal static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim()))).ToLowerInvariant();
}
