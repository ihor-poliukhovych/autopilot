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
/// Picks the knowledge entries for an agent run: the entries chosen for the role first, then the best search hits
/// for the task text, all within a token budget. Skill entries are never placed in full: see <see cref="Skills"/>.
/// </summary>
public static class KbContextAssembler
{
    public const int DefaultTokenBudget = 6000;
    private const int SearchLimit = 50;

    /// <summary>
    /// Whether an entry is chosen for a role without a search: entries with roles go only to those roles; entries
    /// without roles go to every role when always=true, and to a role whose name is one of their tags.
    /// </summary>
    public static bool IsChosenFor(KbEntry entry, string role)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Roles.Count > 0) return entry.Roles.Contains(role, StringComparer.OrdinalIgnoreCase);
        return entry.Always || entry.Tags.Contains(role, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Whether a role may see an entry at all: entries with roles are kept from every other role.</summary>
    public static bool IsVisibleTo(KbEntry entry, string role) =>
        entry.Roles.Count == 0 || entry.Roles.Contains(role, StringComparer.OrdinalIgnoreCase);

    public static bool IsSkill(KbEntry entry) => string.Equals(entry.Kind, "skill", StringComparison.OrdinalIgnoreCase);

    /// <summary>The skill entries a role may load on demand, by title.</summary>
    public static IReadOnlyList<KbEntry> Skills(IEnumerable<KbEntry> entries, string role) =>
        entries.Where(e => IsSkill(e) && IsVisibleTo(e, role))
            .GroupBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

    public static KbContextResult Assemble(IEnumerable<KbEntry> entries, string dbPath, string role, string taskText, int tokenBudget = DefaultTokenBudget)
    {
        var items = new List<KbContextItem>();
        if (tokenBudget <= 0) return new KbContextResult(items);

        var list = entries.Where(e => !IsSkill(e)).ToList();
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
            if (IsChosenFor(entry, role)) TryAdd(entry, true);
        }

        if (!string.IsNullOrWhiteSpace(taskText) && File.Exists(dbPath))
        {
            var byPath = new Dictionary<string, KbEntry>(StringComparer.Ordinal);
            foreach (var e in list.Where(e => IsVisibleTo(e, role))) byPath.TryAdd(e.Path, e);
            foreach (var hit in KbIndex.Search(dbPath, taskText, limit: SearchLimit))
                if (byPath.TryGetValue(hit.Path, out var entry)) TryAdd(entry, false);
        }

        return new KbContextResult(items);
    }
}
