using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Knowledge;

public sealed record KbIndexResult(int Indexed, int Skipped, int Removed);

public sealed record KbSearchHit(string Path, string Kind, IReadOnlyList<string> Tags, string Heading, int Tokens, string Snippet);

/// <summary>One heading section of an entry.</summary>
public sealed record KbChunk(string Heading, string Text, int Tokens);

/// <summary>
/// A SQLite FTS5 search index over the knowledge base entries: one chunk per heading, with the entry path,
/// kind, tags and token size. A content hash per file lets a rebuild skip files that did not change.
/// </summary>
public static class KbIndex
{
    public const string FileName = "kb-index.db";

    public static string DbPath(string outFolder) => Path.Combine(outFolder, FileName);

    /// <summary>Splits an entry body at markdown headings (outside code fences). Text before the first heading belongs to the title.</summary>
    public static IReadOnlyList<KbChunk> Chunk(string title, string body)
    {
        var chunks = new List<KbChunk>();
        var heading = title;
        var text = new StringBuilder();
        var fenced = false;

        void Flush()
        {
            var t = text.ToString().Trim();
            if (t.Length > 0) chunks.Add(new KbChunk(heading, t, EstimateTokens(t)));
            text.Clear();
        }

        foreach (var line in body.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
                fenced = !fenced;
            if (!fenced && IsHeading(line, out var h))
            {
                Flush();
                heading = h;
                continue;
            }

            text.AppendLine(line);
        }

        Flush();
        return chunks;
    }

    public static int EstimateTokens(string text) => (text.Length + 3) / 4;

    private static bool IsHeading(string line, out string heading)
    {
        heading = "";
        var n = 0;
        while (n < line.Length && line[n] == '#') n++;
        if (n is < 1 or > 6 || n >= line.Length || line[n] != ' ') return false;
        heading = line[n..].Trim().TrimEnd('#').Trim();
        return heading.Length > 0;
    }

    /// <summary>
    /// Indexes added or changed files, removes deleted ones. <paramref name="force"/> rebuilds everything.
    /// <paramref name="extraEntries"/> are entries that do not live in the project (the home entries, ADR 0129): their text is the entry body.
    /// </summary>
    public static KbIndexResult Build(string projectRoot, string dbPath, string? kbPath = null, bool force = false, string? workspaceRoot = null, IReadOnlyList<KbEntry>? extraEntries = null)
    {
        var root = Path.GetFullPath(projectRoot);
        var entries = KnowledgeScanner.ScanWithWorkspace(root, workspaceRoot, kbPath).Entries;
        var overlay = string.IsNullOrWhiteSpace(workspaceRoot) ? null : Path.GetFullPath(workspaceRoot);
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var db = Open(dbPath);
        using var tx = Autopilot.Core.Workspace.Workspace.BeginWrite(db);
        if (force)
        {
            Exec(db, tx, "DELETE FROM files");
            Exec(db, tx, "DELETE FROM chunks");
        }

        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var cmd = Command(db, tx, "SELECT path, hash FROM files"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) known[r.GetString(0)] = r.GetString(1);

        int indexed = 0, skipped = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var extra = extraEntries ?? [];
        foreach (var entry in entries.Concat(extra))
        {
            if (!seen.Add(entry.Path)) continue;
            string content;
            if (extra.Contains(entry))
            {
                content = entry.Body;
            }
            else
            {
                var file = overlay is not null && File.Exists(Path.Combine(overlay, entry.Path)) ? Path.Combine(overlay, entry.Path) : Path.Combine(root, entry.Path);
                try { content = File.ReadAllText(file); }
                catch { seen.Remove(entry.Path); continue; }
            }

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Kind + "\0" + content)));
            if (known.TryGetValue(entry.Path, out var old) && old == hash)
            {
                skipped++;
                continue;
            }

            Exec(db, tx, "DELETE FROM chunks WHERE path = $p", ("$p", entry.Path));
            var tags = TagsColumn(entry.Tags);
            foreach (var chunk in Chunk(entry.Title, entry.Body))
            {
                Exec(db, tx, "INSERT INTO chunks(text, heading, path, kind, tags, tokens) VALUES($t, $h, $p, $k, $g, $n)",
                    ("$t", chunk.Text), ("$h", chunk.Heading), ("$p", entry.Path), ("$k", entry.Kind), ("$g", tags), ("$n", chunk.Tokens));
            }

            Exec(db, tx, "INSERT OR REPLACE INTO files(path, hash) VALUES($p, $h)", ("$p", entry.Path), ("$h", hash));
            indexed++;
        }

        var removed = 0;
        foreach (var path in known.Keys.Where(p => !seen.Contains(p)))
        {
            Exec(db, tx, "DELETE FROM chunks WHERE path = $p", ("$p", path));
            Exec(db, tx, "DELETE FROM files WHERE path = $p", ("$p", path));
            removed++;
        }

        tx.Commit();
        return new KbIndexResult(indexed, skipped, removed);
    }

    /// <summary>
    /// Ranked chunks (best match first). A chunk that matches more query words ranks higher.
    /// The snippet wraps each matched word in <paramref name="open"/> and <paramref name="close"/>.
    /// </summary>
    public static IReadOnlyList<KbSearchHit> Search(string dbPath, string query, string? kind = null, string? tag = null, int limit = 10, string open = "[", string close = "]")
    {
        var match = MatchExpression(query);
        if (match is null || limit < 1) return [];

        using var db = Open(dbPath);
        var sql = "SELECT path, kind, tags, heading, tokens, snippet(chunks, 0, $open, $close, '...', 16) FROM chunks WHERE chunks MATCH $q";
        if (kind is not null) sql += " AND kind = $k";
        if (tag is not null) sql += " AND tags LIKE $g ESCAPE '\\'";
        sql += " ORDER BY bm25(chunks) LIMIT $l";

        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$q", match);
        cmd.Parameters.AddWithValue("$l", limit);
        cmd.Parameters.AddWithValue("$open", open);
        cmd.Parameters.AddWithValue("$close", close);
        if (kind is not null) cmd.Parameters.AddWithValue("$k", kind);
        if (tag is not null)
        {
            var escaped = tag.ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            cmd.Parameters.AddWithValue("$g", "%|" + escaped + "|%");
        }

        var hits = new List<KbSearchHit>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var tags = r.GetString(2).Split('|', StringSplitOptions.RemoveEmptyEntries);
            hits.Add(new KbSearchHit(r.GetString(0), r.GetString(1), tags, r.GetString(3), r.GetInt32(4), r.GetString(5).Replace('\n', ' ').Replace('\r', ' ')));
        }

        return hits;
    }

    private static string? MatchExpression(string query)
    {
        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var c in query)
        {
            if (char.IsLetterOrDigit(c)) current.Append(c);
            else if (current.Length > 0) { words.Add(current.ToString()); current.Clear(); }
        }

        if (current.Length > 0) words.Add(current.ToString());
        return words.Count == 0 ? null : string.Join(" OR ", words.Distinct(StringComparer.OrdinalIgnoreCase).Select(w => "\"" + w + "\""));
    }

    private static string TagsColumn(IReadOnlyList<string> tags) =>
        tags.Count == 0 ? "" : "|" + string.Join("|", tags.Select(t => t.ToLowerInvariant())) + "|";

    private static SqliteConnection Open(string dbPath)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        db.Open();
        Autopilot.Core.Workspace.Workspace.ConfigureConnection(db, Autopilot.Core.Workspace.Workspace.DefaultBusyTimeout);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS files(path TEXT PRIMARY KEY, hash TEXT NOT NULL);
            CREATE VIRTUAL TABLE IF NOT EXISTS chunks USING fts5(
                text, heading UNINDEXED, path UNINDEXED, kind UNINDEXED, tags UNINDEXED, tokens UNINDEXED);
            """;
        cmd.ExecuteNonQuery();
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static void Exec(SqliteConnection db, SqliteTransaction tx, string sql, params (string Name, object Value)[] args)
    {
        using var cmd = Command(db, tx, sql, args);
        cmd.ExecuteNonQuery();
    }
}
