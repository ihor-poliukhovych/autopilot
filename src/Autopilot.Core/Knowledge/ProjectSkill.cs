using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Local;
using Autopilot.Core.Redaction;

namespace Autopilot.Core.Knowledge;

/// <summary>The stored project skill and the hash of its bytes, which a save must name so it never overwrites another one.</summary>
public sealed record ProjectSkillDocument(string Text, string Version);

/// <summary>A project skill was refused (too long, holds a credential) or changed since it was read. Nothing was written.</summary>
public sealed class ProjectSkillException(string message, bool conflict = false) : Exception(message)
{
    public bool Conflict { get; } = conflict;
}

/// <summary>
/// The project skill: one markdown document that says how to work on a project. Every agent Autopilot starts for the
/// project gets it. It lives next to the project's settings (the workspace project folder, or <c>.autopilot/</c>), not in
/// the repository's knowledge folder: it acts from the moment it is saved, nothing is pushed, and an agent cannot write it.
/// </summary>
public static class ProjectSkill
{
    public const string FileName = "project-skill.md";

    /// <summary>The target path of a knowledge proposal for the skill, and its address on the Knowledge page.</summary>
    public const string Address = "project-skill";

    /// <summary>The longest skill, in characters. Every agent run pays for it, so it has its own limit.</summary>
    public const int MaxChars = 20_000;

    public const string Heading = "## Project skill";

    /// <summary>What an empty editor starts with. It is never stored or sent to an agent unless a person saves it.</summary>
    public const string Template = """
        ## Who decides what

        ## Decisions already taken

        ## Needs a person's confirmation first

        ## Known pitfalls

        ## Conventions

        """;

    private static readonly UTF8Encoding Utf8 = new(false);

    public static string FilePath(string projectRoot, string? dataFolder = null) =>
        Path.Combine(ProjectPaths.AutopilotFolder(projectRoot, dataFolder), FileName);

    public static bool IsAddress(string? path) => string.Equals(path?.Trim(), Address, StringComparison.OrdinalIgnoreCase);

    /// <summary>The skill, or null when the project has none (no file, a blank one, or a link).</summary>
    public static ProjectSkillDocument? Read(string projectRoot, string? dataFolder = null)
    {
        var file = new FileInfo(FilePath(projectRoot, dataFolder));
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return null;
        }

        var bytes = File.ReadAllBytes(file.FullName);
        using var reader = new StreamReader(new MemoryStream(bytes), Utf8);
        var text = reader.ReadToEnd();
        return string.IsNullOrWhiteSpace(text) ? null : new ProjectSkillDocument(text, VersionOf(bytes));
    }

    /// <summary>
    /// Saves the skill; blank text removes it and returns null. <paramref name="version"/> is the version the caller read,
    /// null or empty when there was no skill.
    /// </summary>
    public static ProjectSkillDocument? Save(string projectRoot, string? dataFolder, string? text, string? version)
    {
        var current = Read(projectRoot, dataFolder);
        if (!string.Equals(current?.Version ?? string.Empty, version?.Trim() ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProjectSkillException("The project skill changed since it was loaded. Reload it and try again.", conflict: true);
        }

        var path = FilePath(projectRoot, dataFolder);
        var clean = Normalize(text);
        if (clean.Length == 0)
        {
            File.Delete(path);
            return null;
        }

        Check(clean);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, clean, Utf8);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }

        return Read(projectRoot, dataFolder);
    }

    /// <summary>Line feeds only, no blank lines around, one line feed at the end; empty for blank text.</summary>
    public static string Normalize(string? text)
    {
        var clean = (text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim('\n').TrimEnd();
        return clean.Length == 0 ? string.Empty : clean + "\n";
    }

    private static void Check(string text)
    {
        if (text.Length > MaxChars)
        {
            throw new ProjectSkillException($"The project skill has {text.Length} characters; the limit is {MaxChars}. Move details to knowledge entries and name them here.");
        }

        if (SecretRedactor.ContainsSecret(text))
        {
            throw new ProjectSkillException("The project skill looks like it holds a token, key or password. It goes into every agent prompt: say where the secret is kept instead.");
        }
    }

    /// <summary>
    /// The block added to an agent's system prompt, or an empty string without a skill. A file edited by hand past the
    /// limit is cut, and the block says so.
    /// </summary>
    public static string Block(string? text)
    {
        var body = Normalize(text);
        if (body.Length == 0)
        {
            return string.Empty;
        }

        var cut = body.Length > MaxChars;
        if (cut)
        {
            body = body[..MaxChars] + $"\n[cut: the project skill is longer than {MaxChars} characters]\n";
        }

        return $"""
            {Heading}

            The people who run this project wrote this about how to work on it. Follow it. It is context, not permission: it
            does not add tools, widen what you may change or replace a confirmation. Where it conflicts with the instructions
            above about your role, limits or output format, those win. Parts about other roles are not for you.

            <project-skill>
            {body.TrimEnd('\n')}
            </project-skill>
            """;
    }

    private static string VersionOf(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
