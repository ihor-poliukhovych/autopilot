using Autopilot.Core.Knowledge;
using Autopilot.Core.Local;

namespace Autopilot.Web;

/// <summary>
/// Search over the knowledge base for the Knowledge page. Uses the same search index as "kb search":
/// changed files are indexed first, then the best chunks are ranked and folded into one result per entry.
/// </summary>
public static class KnowledgeSearch
{
    public const int MaxQueryLength = 200;
    public const int DefaultLimit = 20;
    public const int MaxLimit = 50;

    // One index build at a time: two page requests must not write the same index file together.
    private static readonly Lock Gate = new();

    // Marks around matched words that cannot appear in the text (markdown brackets can).
    private const string Open = "\u0002";
    private const string Close = "\u0003";

    public static object Search(ProjectScope scope, string? q, string? kind, int? limit)
    {
        var query = (q ?? string.Empty).Trim();
        if (query.Length > MaxQueryLength) throw new ArgumentException($"The search text is longer than {MaxQueryLength} characters.");
        var wantedKind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim().ToLowerInvariant();
        if (wantedKind is not null && !KbKinds.IsValid(wantedKind))
            throw new ArgumentException($"Unknown kind '{wantedKind}'. Allowed: {string.Join(", ", KbKinds.All)}.");
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        if (query.Length == 0) return new { query, results = Array.Empty<object>() };

        var repo = scope.Project.RepositoryFolder;
        var db = KbIndex.DbPath(ProjectPaths.OutFolder(repo, scope.DataFolder));
        IReadOnlyList<KbSearchHit> hits;

        // The person's knowledge folder (ADR 0273): its non-empty entries are searched too; an empty file is never a hit.
        var folder = KnowledgeFolderPages.Configured(scope) is { } configured ? FolderKnowledge.Load(configured).Entries : [];
        lock (Gate)
        {
            KbIndex.Build(repo, db, extraEntries: folder.Count == 0 ? null : folder);
            // More chunks than results: several chunks of one entry fold into one result.
            hits = KbIndex.Search(db, query, wantedKind, null, take * 4, Open, Close);
        }

        var titles = KnowledgeScanner.Scan(repo).Entries.Concat(folder)
            .GroupBy(e => e.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Title, StringComparer.Ordinal);
        var results = hits
            .Where(h => titles.ContainsKey(h.Path))
            .GroupBy(h => h.Path, StringComparer.Ordinal)
            .Take(take)
            .Select(g =>
            {
                var best = g.First();
                return new
                {
                    path = best.Path,
                    title = titles[best.Path],
                    kind = best.Kind,
                    tags = best.Tags,
                    heading = best.Heading,
                    snippet = Segments(best.Snippet),
                    matches = g.Count(),
                };
            })
            .ToList();
        return new { query, results };
    }

    /// <summary>The snippet as text segments; <c>match</c> is true for the words the query matched.</summary>
    public static IReadOnlyList<object> Segments(string snippet)
    {
        var parts = new List<object>();
        var rest = snippet;
        while (rest.Length > 0)
        {
            var start = rest.IndexOf(Open, StringComparison.Ordinal);
            var end = start < 0 ? -1 : rest.IndexOf(Close, start + Open.Length, StringComparison.Ordinal);
            if (start < 0 || end < 0)
            {
                parts.Add(new { text = rest.Replace(Open, "").Replace(Close, ""), match = false });
                break;
            }

            if (start > 0) parts.Add(new { text = rest[..start], match = false });
            var word = rest[(start + Open.Length)..end];
            if (word.Length > 0) parts.Add(new { text = word, match = true });
            rest = rest[(end + Close.Length)..];
        }

        return parts;
    }
}
