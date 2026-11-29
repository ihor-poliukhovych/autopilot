namespace Autopilot.Core.Knowledge;

/// <summary>One entry placed in an agent's context, with its token count.</summary>
public sealed record KbContextItem(KbEntry Entry, int Tokens, bool Always);

/// <summary>The assembled context: included items in order, the total tokens and the included entry paths.</summary>
public sealed record KbContextResult(IReadOnlyList<KbContextItem> Items)
{
    public int TotalTokens => Items.Sum(i => i.Tokens);
    public IReadOnlyList<string> Paths => Items.Select(i => i.Entry.Path).ToList();
}

/// <summary>
/// Picks the knowledge entries for an agent run: always-entries for the role first, then the best search hits
/// for the task text, all within a token budget.
/// </summary>
public static class KbContextAssembler
{
    public const int DefaultTokenBudget = 6000;
    private const int SearchLimit = 50;

    public static KbContextResult Assemble(IEnumerable<KbEntry> entries, string dbPath, string role, string taskText, int tokenBudget = DefaultTokenBudget)
    {
        var items = new List<KbContextItem>();
        if (tokenBudget <= 0) return new KbContextResult(items);

        var list = entries.ToList();
        var included = new HashSet<string>(StringComparer.Ordinal);
        var used = 0;

        bool TryAdd(KbEntry entry, bool always)
        {
            if (included.Contains(entry.Path)) return false;
            var tokens = KbIndex.EstimateTokens(entry.Body);
            if (used + tokens > tokenBudget) return false;
            used += tokens;
            included.Add(entry.Path);
            items.Add(new KbContextItem(entry, tokens, always));
            return true;
        }

        foreach (var entry in list)
        {
            if (!entry.Always) continue;
            if (entry.Roles.Count > 0 && !entry.Roles.Contains(role, StringComparer.OrdinalIgnoreCase)) continue;
            TryAdd(entry, true);
        }

        if (!string.IsNullOrWhiteSpace(taskText) && File.Exists(dbPath))
        {
            var byPath = new Dictionary<string, KbEntry>(StringComparer.Ordinal);
            foreach (var e in list) byPath.TryAdd(e.Path, e);
            foreach (var hit in KbIndex.Search(dbPath, taskText, limit: SearchLimit))
                if (byPath.TryGetValue(hit.Path, out var entry)) TryAdd(entry, false);
        }

        return new KbContextResult(items);
    }
}
