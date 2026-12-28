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
        var mine = File.Exists(workspaceFile) ? StartCommandOf(workspaceFile) : null;
        var bytes = File.ReadAllBytes(repositoryFile);
        var spans = Values(bytes);
        if (spans.Count == 0 && mine is null)
        {
            File.Copy(repositoryFile, workspaceFile, overwrite: true);
            return false;
        }

        // The repository's values become null in place, so the comments stay.
        var text = new List<byte>(bytes);
        foreach (var (start, end) in spans.OrderByDescending(s => s.Start))
        {
            text.RemoveRange(start, end - start);
            text.InsertRange(start, "null"u8.ToArray());
        }

        File.WriteAllBytes(workspaceFile, [.. text]);
        if (mine is not null)
        {
            // Only here the file is written anew (its comments are lost): the person's own value has to go back in.
            var config = ConfigLoader.LoadFile(workspaceFile);
            ConfigLoader.SaveFile(config with { Pool = (config.Pool ?? new PoolConfig()) with { StartCommand = mine } }, workspaceFile);
        }

        return spans.Count > 0;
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

    /// <summary>Where the values of <c>pool.startCommand</c> are in the file, whatever the case of the two keys.</summary>
    private static List<(int Start, int End)> Values(byte[] bytes)
    {
        var offset = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var reader = new Utf8JsonReader(bytes.AsSpan(offset), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var found = new List<(int, int)>();
        var inPool = false;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.CurrentDepth == 1)
            {
                inPool = string.Equals(reader.GetString(), "pool", StringComparison.OrdinalIgnoreCase);
            }
            else if (reader.CurrentDepth == 2 && inPool && string.Equals(reader.GetString(), "startCommand", StringComparison.OrdinalIgnoreCase))
            {
                reader.Read();
                if (reader.TokenType != JsonTokenType.Null)
                {
                    var start = offset + (int)reader.TokenStartIndex;
                    reader.Skip();
                    found.Add((start, offset + (int)reader.BytesConsumed));
                }
            }
        }

        return found;
    }
}
