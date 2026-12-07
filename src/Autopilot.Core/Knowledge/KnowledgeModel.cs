namespace Autopilot.Core.Knowledge;

public static class KbKinds
{
    public const string Adr = "adr";
    public const string Note = "note";

    public static readonly IReadOnlyList<string> All = ["adr", "rule", "skill", "glossary", "context", "feature", "epic", "note"];

    public static bool IsValid(string? kind) => kind is not null && All.Contains(kind, StringComparer.Ordinal);
}

public enum KbIssueSeverity { Warning, Error }

public sealed record KbIssue(KbIssueSeverity Severity, string Message);

/// <summary>One markdown entry. <see cref="Path"/> is relative to the project root, with '/' separators.</summary>
public sealed record KbEntry
{
    public required string Path { get; init; }
    public required string Title { get; init; }
    public required string Kind { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public string? Status { get; init; }
    /// <summary>Optional one-line summary (front matter <c>summary</c>); null when missing.</summary>
    public string? Summary { get; init; }
    public DateOnly? Updated { get; init; }
    public DateOnly? Reviewed { get; init; }
    /// <summary>Ids of the tasks that produced or changed the entry.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];
    public bool Always { get; init; }
    public IReadOnlyList<string> Roles { get; init; } = [];
    /// <summary>The project file this entry was migrated from (front matter <c>origin</c>), for example a former <c>context</c> file.</summary>
    public string? Origin { get; init; }
    public string Body { get; init; } = "";
    public bool HasFrontMatter { get; init; }
    public IReadOnlyList<KbIssue> Issues { get; init; } = [];
    public bool IsValid => Issues.All(i => i.Severity != KbIssueSeverity.Error);
}

/// <summary>A folder (no entry) or an entry; <see cref="Path"/> is project-relative, '/' separated.</summary>
public sealed class KbNode
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public KbEntry? Entry { get; init; }
    public bool IsFolder => Entry is null;
    public List<KbNode> Children { get; } = [];
}

public sealed class KbTree
{
    public required KbNode Root { get; init; }
    /// <summary>The docs/adr folder, read as kind adr, when it exists outside the knowledge folder.</summary>
    public KbNode? AdrRoot { get; init; }
    public required IReadOnlyList<KbEntry> Entries { get; init; }

    public KbEntry? Find(string path) => Entries.FirstOrDefault(e => e.Path == path);
}
