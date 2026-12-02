using System.Text;
using System.Text.Json;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>
/// The starter entries every project gets once: normal, editable knowledge files with a short template and a hint.
/// A file is written only when it does not exist, and every path is recorded in the workspace, so an entry a person
/// edited is never overwritten and one a person deleted does not come back.
/// </summary>
public static class KnowledgeStarters
{
    public const string MarkerFile = "kb-starters.json";

    private sealed record Starter(string Path, string Title, string Kind, string[] Tags, string Body);

    private const string Hint = "> Hint: replace the text in angle brackets with what is true for this project. Delete this line when you are done. ";

    private static readonly Starter[] All =
    [
        new("rules/engineering-rules.md", "Engineering rules", "rule", ["starter"],
            Hint + "Set `always: true` on this entry to add it to every agent's context.\n\n# Engineering rules\n\n- <How the code is organised and which patterns to follow.>\n- <What must never be changed without a person, for example public contracts.>\n- <How errors and logs are handled.>\n"),
        new("rules/commit-and-pull-request-rules.md", "Commit and pull request rules", "rule", ["starter"],
            Hint + "Agents read this before they write a commit message or a pull request.\n\n# Commit and pull request rules\n\n- Commit title: <format, for example a conventional title>.\n- Pull request title and description: <what to write and what to leave out>.\n- Size: <how big one pull request may be>.\n"),
        new("rules/forbidden-words-and-names.md", "Forbidden words and names", "rule", ["starter"],
            Hint + "List words, product names or people that must not appear in code, comments, commits or pull requests.\n\n# Forbidden words and names\n\n- <word or name> - <why, and what to write instead>\n"),
        new("rules/who-may-merge.md", "Who may merge", "rule", ["starter"],
            Hint + "State who merges and under which conditions.\n\n# Who may merge\n\n- Merges are done by: <a person or a role>.\n- Needed before a merge: <checks, reviews, approvals>.\n- Agents never merge.\n"),
        new("skills/how-to-run-the-tests.md", "How to run the tests", "skill", ["starter"],
            Hint + "An agent loads this by its title when it has to run the tests.\n\n# How to run the tests\n\n1. <Command that prepares the project.>\n2. <Command that runs all tests.>\n3. <Command that runs one test project or one test.>\n\nWhat a passing run looks like: <expected output>.\n"),
        new("skills/how-to-review-a-change.md", "How to review a change", "skill", ["starter"],
            Hint + "An agent loads this by its title when it reviews a change.\n\n# How to review a change\n\n1. <What to read first.>\n2. <What to check: behaviour, tests, risk paths, naming.>\n3. <How to word a finding: file, line, what is wrong, what to do.>\n"),
        new("decisions/index.md", "Decisions", "adr", ["starter"],
            Hint + "List every decision record here, newest first.\n\n# Decisions\n\n| Record | Title | Status |\n|---|---|---|\n| <D-001> | <Title> | <accepted> |\n\nSee the [decision template](decision-template.md) for how to write one.\n"),
        new("decisions/decision-template.md", "Decision template", "adr", ["starter"],
            Hint + "Copy this file for each new decision.\n\n# <Title of the decision>\n\n- Status: <proposed, accepted or replaced>\n- Date: <yyyy-mm-dd>\n\n## Context\n\n<What forced the decision and what was tried.>\n\n## Decision\n\n<What was decided, in one or two sentences.>\n\n## Consequences\n\n<What gets easier, what gets harder, what to watch.>\n"),
        new("glossary/project-terms.md", "Project terms", "glossary", ["starter"],
            Hint + "One line per term, so agents use the words the team uses.\n\n# Project terms\n\n- **<Term>**: <what it means here, and what it is not>.\n"),
        new("context/project-context.md", "Project context", "context", ["starter"],
            Hint + "The onboarding analysis can fill this in later; until then it is a template.\n\n# Project context\n\n## What the project is\n\n<One paragraph: who uses it and what it does.>\n\n## How it is built\n\n<Languages, frameworks, main parts and how they talk to each other.>\n\n## Where things live\n\n- <folder>: <what is in it>\n"),
    ];

    /// <summary>The paths of the starter entries, relative to the project root.</summary>
    public static IReadOnlyList<string> Paths { get; } = [.. All.Select(s => Full(s.Path))];

    private static string Full(string path) => KnowledgeScanner.DefaultKbPath + "/" + path;

    /// <summary>Creates the starter entries that were never created for this project. Returns the paths it wrote.</summary>
    public static IReadOnlyList<string> EnsureCreated(ProjectScope scope)
    {
        var marker = Path.Combine(scope.DataFolder, MarkerFile);
        var done = Read(marker);
        var written = new List<string>();
        foreach (var starter in All)
        {
            var rel = Full(starter.Path);
            if (done.Contains(rel)) continue;
            var abs = Path.Combine(scope.Project.RepositoryFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(abs))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
                try
                {
                    using var stream = new FileStream(abs, FileMode.CreateNew, FileAccess.Write);
                    stream.Write(new UTF8Encoding(false).GetBytes(Render(starter)));
                    written.Add(rel);
                }
                catch (IOException) when (File.Exists(abs))
                {
                    // Someone created it a moment ago: it is theirs.
                }
            }

            done.Add(rel);
        }

        if (written.Count > 0 || !File.Exists(marker))
        {
            Directory.CreateDirectory(scope.DataFolder);
            File.WriteAllText(marker, JsonSerializer.Serialize(done.Order(StringComparer.Ordinal), new JsonSerializerOptions { WriteIndented = true }));
        }

        return written;
    }

    private static string Render(Starter s) =>
        $"---\ntitle: {s.Title}\nkind: {s.Kind}\ntags: [{string.Join(", ", s.Tags)}]\n---\n{s.Body}";

    private static HashSet<string> Read(string marker)
    {
        try
        {
            return File.Exists(marker)
                ? new HashSet<string>(JsonSerializer.Deserialize<string[]>(File.ReadAllText(marker)) ?? [], StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
