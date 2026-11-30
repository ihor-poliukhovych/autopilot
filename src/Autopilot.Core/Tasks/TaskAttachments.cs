using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Tasks;

/// <summary>
/// The images of a project's task descriptions, kept as files in <c>projects/&lt;key&gt;/attachments/</c> of the
/// workspace. A description refers to one as <c>![text](attachment:&lt;name&gt;)</c>. The store makes every name
/// itself (a hash of the content plus the extension of the detected type), so a name never holds a path, and the
/// same image is stored once. Only PNG, JPEG, GIF and WebP are taken, told apart by their first bytes; SVG is not
/// taken because it can hold scripts.
/// </summary>
public sealed partial class TaskAttachments(string folder)
{
    public const string FolderName = "attachments";

    /// <summary>What a description writes before the name.</summary>
    public const string Scheme = "attachment:";

    public const int MaxBytes = 5 * 1024 * 1024;

    public const string AllowedTypesText = "PNG, JPEG, GIF or WebP";

    public string Folder { get; } = Path.GetFullPath(folder);

    public static TaskAttachments For(Workspace.Workspace workspace, string projectKey) =>
        new(Path.Combine(workspace.ProjectFolder(projectKey), FolderName));

    [GeneratedRegex(@"\A[0-9a-f]{32}\.(?:png|jpg|gif|webp)\z")]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"attachment:([0-9a-f]{32}\.(?:png|jpg|gif|webp))(?![0-9A-Za-z])")]
    private static partial Regex ReferenceRegex();

    /// <summary>True only for a name this store can have made.</summary>
    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    public static string ContentType(string name) => Path.GetExtension(name) switch
    {
        ".png" => "image/png",
        ".jpg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "application/octet-stream",
    };

    /// <summary>The extension of the image type the first bytes show, or null for anything else.</summary>
    public static string? DetectExtension(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return ".png";
        }

        if (content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
        {
            return ".jpg";
        }

        if (content.StartsWith("GIF87a"u8) || content.StartsWith("GIF89a"u8))
        {
            return ".gif";
        }

        return content.Length >= 12 && content.StartsWith("RIFF"u8) && content[8..12].SequenceEqual("WEBP"u8) ? ".webp" : null;
    }

    /// <summary>The message for an image over <see cref="MaxBytes"/>.</summary>
    public static string TooLargeMessage => $"The image is larger than {MaxBytes / (1024 * 1024)} MB. Make it smaller and add it again.";

    /// <summary>Stores an image and returns its name. Refuses an empty, too large or unknown content.</summary>
    public string Save(ReadOnlySpan<byte> content)
    {
        if (content.Length > MaxBytes)
        {
            throw new Workspace.WorkspaceException(TooLargeMessage);
        }

        var extension = DetectExtension(content)
            ?? throw new Workspace.WorkspaceException($"Only {AllowedTypesText} images can be added.");
        var name = Convert.ToHexStringLower(SHA256.HashData(content))[..32] + extension;
        var path = Path.Combine(Folder, name);
        if (File.Exists(path))
        {
            return name;
        }

        Directory.CreateDirectory(Folder);
        // Written beside the target and then renamed, so a reader never sees half a file.
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                stream.Write(content);
            }

            try
            {
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another process stored the same image first.
            }
        }
        finally
        {
            File.Delete(temporary);
        }

        return name;
    }

    /// <summary>Stores an image from a file on this computer (the CLI) and returns its name.</summary>
    public string SaveFile(string source)
    {
        var info = new FileInfo(source);
        if (!info.Exists)
        {
            throw new Workspace.WorkspaceException($"There is no file {source}.");
        }

        return info.Length > MaxBytes
            ? throw new Workspace.WorkspaceException(TooLargeMessage)
            : Save(File.ReadAllBytes(source));
    }

    /// <summary>The full path of a stored image, or null: a bad name, no such file, or a link someone put there.</summary>
    public string? Find(string? name)
    {
        if (!IsValidName(name))
        {
            return null;
        }

        var file = new FileInfo(Path.Combine(Folder, name!));
        return file.Exists && file.LinkTarget is null ? file.FullName : null;
    }

    /// <summary>The names a text refers to, each once, in the order of first use.</summary>
    public static IReadOnlyList<string> ReferencedNames(string? text) =>
        ReferenceRegex().Matches(text ?? string.Empty).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The stored images a description refers to. A reference to a missing file is left out.</summary>
    public IReadOnlyList<WorkItemImage> ImagesIn(string? text) =>
        ReferencedNames(text)
            .Select(name => Find(name) is { } path ? new WorkItemImage(name, path) : null)
            .Where(image => image is not null)
            .Select(image => image!)
            .ToList();

    /// <summary>The markdown line for an image; characters that would end the text part early are dropped.</summary>
    public static string Markdown(string? altText, string name)
    {
        var alt = new string((altText ?? string.Empty).Where(c => c is not ('[' or ']' or '(' or ')') && !char.IsControl(c)).ToArray()).Trim();
        return $"![{(alt.Length == 0 ? "image" : alt)}]({Scheme}{name})";
    }
}
