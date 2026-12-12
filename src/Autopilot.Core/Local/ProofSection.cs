using System.Text;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Local;

/// <summary>
/// The "Proof" section of the draft (ADR 0159): the screenshots of a changed page before and after, or a measured pair for a change
/// nobody sees in a page. The images are kept with the task, in the <c>proof</c> folder of its run folder, by the same store that keeps
/// the images of task descriptions (<see cref="TaskAttachments"/>: it checks the type and the size, and names a file by its content).
/// A UI task always gets the section; when no proof could be made it says so and the task is not blocked. Any other task gets
/// the section only when the implementer gave a proof.
/// </summary>
public static class ProofSection
{
    public const string Heading = "Proof";

    /// <summary>The folder of the run folder that holds the stored images.</summary>
    public const string FolderName = "proof";

    /// <summary>The section text, or null when the task needs none.</summary>
    public static string? Render(Evidence evidence, string? runFolder)
    {
        var proof = evidence.SelfReview?.Proof;
        var items = proof?.Items ?? [];
        var unavailable = string.IsNullOrWhiteSpace(proof?.Unavailable) ? null : proof!.Unavailable!.Trim();
        if (items.Count == 0 && unavailable is null && !evidence.ProofRequested)
        {
            return null;
        }

        var text = new StringBuilder();
        text.AppendLine($"## {Heading}");
        text.AppendLine();
        if (items.Count == 0)
        {
            text.AppendLine($"Proof not available: {unavailable ?? "the implementer gave none"}. The task is not blocked by this.");
            text.AppendLine();
            return text.ToString();
        }

        var files = runFolder is null ? null : new TaskAttachments(Path.Combine(runFolder, FolderName));
        foreach (var item in items)
        {
            var label = OneLine(item.Label);
            text.AppendLine($"### {label}");
            text.AppendLine();
            AppendImage(text, "Before", label, item.BeforeImage, files);
            AppendImage(text, "After", label, item.AfterImage, files);
            AppendValue(text, "Before", item.Before);
            AppendValue(text, "After", item.After);
            text.AppendLine();
        }

        if (unavailable is not null)
        {
            text.AppendLine($"Not available: {unavailable}.");
            text.AppendLine();
        }

        return text.ToString();
    }

    /// <summary>
    /// The proof with every image copied into the <c>proof</c> folder of <paramref name="runFolder"/> and named by its stored path.
    /// An image that cannot be stored keeps its given path, and the draft then says it was not stored.
    /// </summary>
    public static ProofReport Keep(ProofReport proof, string runFolder)
    {
        var files = new TaskAttachments(Path.Combine(runFolder, FolderName));
        string? Store(string? source)
        {
            if (string.IsNullOrWhiteSpace(source))
            {
                return source;
            }

            try
            {
                var info = new FileInfo(source.Trim());
                return Path.IsPathRooted(info.FullName) && info.Exists && info.LinkTarget is null ? files.Find(files.SaveFile(info.FullName)) ?? source : source;
            }
            catch (Exception ex) when (ex is Workspace.WorkspaceException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return source;
            }
        }

        return proof with { Items = proof.Items.Select(i => i with { BeforeImage = Store(i.BeforeImage), AfterImage = Store(i.AfterImage) }).ToList() };
    }

    private static void AppendValue(StringBuilder text, string which, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            text.AppendLine($"- {which}: {OneLine(value)}");
        }
    }

    private static void AppendImage(StringBuilder text, string which, string label, string? source, TaskAttachments? files)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return;
        }

        if (files is null)
        {
            text.AppendLine($"- {which}: `{OneLine(source)}`");
            return;
        }

        try
        {
            var info = new FileInfo(source.Trim());
            if (!Path.IsPathRooted(info.FullName) || !info.Exists || info.LinkTarget is not null)
            {
                text.AppendLine($"- {which}: not stored, there is no such file.");
                return;
            }

            var name = files.SaveFile(info.FullName);
            text.AppendLine($"- {which}: ![{Alt(label)} {which.ToLowerInvariant()}]({FolderName}/{name})");
        }
        catch (Exception ex) when (ex is Workspace.WorkspaceException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            text.AppendLine($"- {which}: not stored ({OneLine(ex.Message)})");
        }
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string Alt(string text) => new(text.Where(c => c is not ('[' or ']' or '(' or ')')).ToArray());
}
