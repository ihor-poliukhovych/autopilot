using System.Text;
using Autopilot.Core.Redaction;

namespace Autopilot.Core.Onboarding.Prompts;

/// <summary>One rule file of the repository given to the analyst so it can mark a Code style statement that conflicts with it.</summary>
public sealed record RuleFile(string RelativePath, string Content, bool Truncated);

/// <summary>
/// Reads the repository's own rule files (CLAUDE.md, AGENTS.md, CONTRIBUTING.md, .claude/rules/*.md), bounded and with
/// secrets redacted (ADR 0119). Read-only.
/// </summary>
public static class RepositoryRuleFiles
{
    public const int MaxBytesPerFile = 16 * 1024;
    public const int MaxTotalBytes = 64 * 1024;

    private static readonly string[] Named = ["CLAUDE.md", "AGENTS.md", "CONTRIBUTING.md"];

    public static IReadOnlyList<RuleFile> Read(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return [];
        }

        var paths = new List<string>(Named);
        var rules = Path.Combine(root, ".claude", "rules");
        if (Directory.Exists(rules))
        {
            paths.AddRange(Directory.EnumerateFiles(rules, "*.md", SearchOption.TopDirectoryOnly)
                .Select(f => ".claude/rules/" + Path.GetFileName(f))
                .Order(StringComparer.Ordinal));
        }

        var files = new List<RuleFile>();
        var total = 0;
        foreach (var rel in paths)
        {
            var full = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full) || total >= MaxTotalBytes)
            {
                continue;
            }

            try
            {
                var bytes = File.ReadAllBytes(full);
                var take = Math.Min(Math.Min(bytes.Length, MaxBytesPerFile), MaxTotalBytes - total);
                var text = SecretRedactor.Redact(Encoding.UTF8.GetString(bytes, 0, take));
                total += take;
                files.Add(new RuleFile(rel, text, take < bytes.Length));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // An unreadable rule file is left out of the prompt; the other files still count.
            }
        }

        return files;
    }
}
