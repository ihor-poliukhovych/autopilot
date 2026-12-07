namespace Autopilot.AzureDevOps;

/// <summary>Narrows a WIQL query to one iteration (a release's). Pure text work; no I/O.</summary>
public static class WiqlIteration
{
    /// <summary>
    /// The query with <c>[System.IterationPath] UNDER '...'</c> added. The configured condition is put in
    /// parentheses, so an OR in it cannot widen the result. A null or blank iteration returns the query unchanged.
    /// </summary>
    public static string Apply(string query, string? iteration)
    {
        ArgumentNullException.ThrowIfNull(query);
        var path = iteration?.Trim().Trim('\\', '/');
        if (string.IsNullOrWhiteSpace(path))
        {
            return query;
        }

        var condition = $"[System.IterationPath] UNDER '{path.Replace("'", "''", StringComparison.Ordinal)}'";
        var (where, end) = FindClauses(query);
        var head = query[..end].TrimEnd();
        var tail = end < query.Length ? " " + query[end..] : string.Empty;
        if (where < 0)
        {
            return $"{head} WHERE {condition}{tail}";
        }

        var afterWhere = where + "WHERE".Length;
        return $"{query[..afterWhere]} ({query[afterWhere..end].Trim()}) AND {condition}{tail}";
    }

    /// <summary>
    /// Where the WHERE keyword starts (-1 without one) and where the condition ends: at ORDER BY, at ASOF or at the end.
    /// Words inside string literals and bracketed field names do not count.
    /// </summary>
    private static (int Where, int End) FindClauses(string query)
    {
        var where = -1;
        var closing = '\0';
        for (var i = 0; i < query.Length; i++)
        {
            var c = query[i];
            if (closing != '\0')
            {
                if (c == closing)
                {
                    closing = '\0';
                }
            }
            else if (c is '\'' or '"')
            {
                closing = c;
            }
            else if (c == '[')
            {
                closing = ']';
            }
            else if (where < 0 && IsWord(query, i, "WHERE"))
            {
                where = i;
            }
            else if (IsWord(query, i, "ASOF") || (IsWord(query, i, "ORDER") && IsWord(query, SkipSpace(query, i + "ORDER".Length), "BY")))
            {
                return (where, i);
            }
        }

        return (where, query.Length);
    }

    private static int SkipSpace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static bool IsWord(string text, int index, string word) =>
        string.Compare(text, index, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0
        && index + word.Length <= text.Length
        && (index == 0 || !IsNameCharacter(text[index - 1]))
        && (index + word.Length == text.Length || !IsNameCharacter(text[index + word.Length]));

    private static bool IsNameCharacter(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '@';
}
