namespace Autopilot.Core.Mcp;

/// <summary>
/// Keeps the repository's <c>.mcp.json</c> as it was over a run in the project's main folder, where no merge gate follows (ADR 0337).
/// Take it before the run and call <see cref="PutBack"/> after it.
/// </summary>
public sealed class RepositoryMcpFile
{
    /// <summary>The name a changed file gets in the run's folder.</summary>
    public const string KeptName = "changed-by-the-run.mcp.json";

    private readonly string _path;
    private readonly byte[]? _content;
    private readonly string? _link;

    private RepositoryMcpFile(string path, byte[]? content, string? link) => (_path, _content, _link) = (path, content, link);

    /// <summary>Reads the file as it is now. A file that exists and cannot be read throws, so the run does not start unguarded.</summary>
    public static RepositoryMcpFile Take(string repositoryFolder)
    {
        var path = Path.Combine(repositoryFolder, ProjectMcpFiles.FileName);
        return new RepositoryMcpFile(path, ContentOf(path), new FileInfo(path).LinkTarget);
    }

    /// <summary>
    /// Puts the file back when it is not as it was, and keeps the changed one in <paramref name="keepFolder"/>. Returns what to tell the
    /// person, or null when nothing changed.
    /// </summary>
    public string? PutBack(string keepFolder)
    {
        var link = new FileInfo(_path).LinkTarget;
        var isFolder = link is null && Directory.Exists(_path);
        var now = isFolder ? null : ContentOf(_path);
        if (!isFolder && link == _link && Same(now, _content))
        {
            return null;
        }

        var kept = Path.Combine(keepFolder, KeptName);
        if (isFolder)
        {
            Directory.CreateDirectory(keepFolder);
            Directory.Move(_path, kept);
        }
        else
        {
            if (now is not null)
            {
                Directory.CreateDirectory(keepFolder);
                File.WriteAllBytes(kept, now);
            }

            // Removes a link itself, never what it leads to.
            File.Delete(_path);
        }

        if (_link is not null)
        {
            File.CreateSymbolicLink(_path, _link);
        }

        if (_content is not null && !Same(ContentOf(_path), _content))
        {
            File.WriteAllBytes(_path, _content);
        }

        return $"The run changed the repository's {ProjectMcpFiles.FileName}, which only a person changes. It was put back as it was before the run"
            + (now is null && !isFolder ? "." : $"; the changed one is kept as {kept}.");
    }

    private static byte[]? ContentOf(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;

    private static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
}
