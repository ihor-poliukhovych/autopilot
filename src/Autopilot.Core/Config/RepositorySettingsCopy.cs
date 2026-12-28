using System.Text;
using System.Text.Json;

namespace Autopilot.Core.Config;

/// <summary>
/// Copies the settings file of a repository into the workspace without <c>pool.startCommand</c> (ADR 0293): it names a program
/// that runs outside the sandbox, and agents write to the repository. A value the workspace copy already has is kept.
/// </summary>
public static class RepositorySettingsCopy
{
    /// <summary>True when the repository file set the key, which was not taken.</summary>
    public static bool Copy(string repositoryFile, string workspaceFile)
    {
        var theirs = ConfigLoader.LoadFile(repositoryFile).Pool?.StartCommand;
        var mine = File.Exists(workspaceFile) ? StartCommandOf(workspaceFile) : null;
        if (theirs is null && mine is null)
        {
            File.Copy(repositoryFile, workspaceFile, overwrite: true);
            return false;
        }

        // Edited as text, so comments and keys this version does not know stay; the encoding of the file stays too.
        var original = File.ReadAllBytes(repositoryFile);
        using var reader = new StreamReader(new MemoryStream(original), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = Encoding.UTF8.GetBytes(reader.ReadToEnd());
        var encoding = reader.CurrentEncoding;
        var mark = encoding.GetPreamble();

        var result = new List<byte>(text);
        foreach (var (start, end, with) in Edits(text, mine).OrderByDescending(e => e.Start))
        {
            result.RemoveRange(start, end - start);
            result.InsertRange(start, Encoding.UTF8.GetBytes(with));
        }

        var encoded = encoding.GetBytes(Encoding.UTF8.GetString([.. result]));
        File.WriteAllBytes(workspaceFile, original.AsSpan().StartsWith(mark) ? [.. mark, .. encoded] : encoded);
        return theirs is not null;
    }

    private static string? StartCommandOf(string path)
    {
        try
        {
            return ConfigLoader.LoadFile(path).Pool?.StartCommand;
        }
        catch (ConfigException)
        {
            return null;
        }
    }

    /// <summary>
    /// What to change in the text, whatever the case of the two keys: every <c>pool.startCommand</c> becomes
    /// <paramref name="mine"/> (or null), and where there is none, <paramref name="mine"/> is put in.
    /// </summary>
    private static List<(int Start, int End, string With)> Edits(byte[] text, string? mine)
    {
        var value = JsonSerializer.Serialize(mine);
        var key = "\"startCommand\": " + value;
        var reader = new Utf8JsonReader(text, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var edits = new List<(int, int, string)>();
        var root = -1;
        var rootEmpty = false;
        var hasPool = false;
        while (reader.Read())
        {
            if (root < 0)
            {
                root = (int)reader.BytesConsumed;
                var next = reader;
                rootEmpty = next.Read() && next.TokenType == JsonTokenType.EndObject;
                continue;
            }

            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1
                || !string.Equals(reader.GetString(), "pool", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            hasPool = true;
            reader.Read();
            if (reader.TokenType == JsonTokenType.Null && mine is not null)
            {
                edits.Add(((int)reader.TokenStartIndex, (int)reader.BytesConsumed, "{ " + key + " }"));
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                continue;
            }

            var brace = (int)reader.BytesConsumed;
            var found = false;
            var empty = true;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                empty = false;
                var isKey = string.Equals(reader.GetString(), "startCommand", StringComparison.OrdinalIgnoreCase);
                reader.Read();
                var start = (int)reader.TokenStartIndex;
                var isNull = reader.TokenType == JsonTokenType.Null;
                reader.Skip();
                if (isKey)
                {
                    found = true;
                    if (mine is not null || !isNull)
                    {
                        edits.Add((start, (int)reader.BytesConsumed, value));
                    }
                }
            }

            if (!found && mine is not null)
            {
                edits.Add((brace, brace, " " + key + (empty ? " " : ",")));
            }
        }

        if (!hasPool && mine is not null)
        {
            edits.Add((root, root, " \"pool\": { " + key + " }" + (rootEmpty ? " " : ",")));
        }

        return edits;
    }
}
