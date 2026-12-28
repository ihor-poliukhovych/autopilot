using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Roles;

/// <summary>
/// The real knowledge keeper: one read-only <c>claude -p</c> run that turns merged tasks and the current entries into
/// proposals. It has no write tool and never touches a file; a person accepts a proposal later.
/// </summary>
public sealed class ClaudeKnowledgeKeeper(IAgentRunner runner, string workingDirectory, string runFolder, string? model = null) : IKnowledgeKeeper
{
    public const string SystemPrompt = """
        You are the knowledge keeper of Autopilot. You keep the project knowledge base (markdown entries under docs/knowledge) true
        after tasks were merged. You only read; you never write a file. Your answer is a list of proposals that a person accepts or rejects.

        You get the tasks merged since the last run (text, diff summary, changed paths) and the current entries.
        Propose only what a future agent or person would miss without it:
        - "new-entry": a topic no entry covers. content is the full entry: front matter (title, kind, tags, sources) and a short body.
          Every new entry has a one-line `summary:` in its front matter that names the symptom or question the entry answers.
          path is a new file under docs/knowledge.
        - "change-entry": an entry is now wrong or incomplete. path is that entry, content is a unified diff against it with
          standard hunk headers that carry line numbers (@@ -start,count +start,count @@), never a section name. Copy the context and
          removed lines exactly from the current file.
        - "mark-stale": an entry may no longer be true after a task. path is that entry, content is the evidence, one or two sentences.

        Also propose an ADR when a merged task made a decision that the code does not show: a default changed, a rule was added,
        an option was rejected. An ADR is a "new-entry" whose path is docs/adr/NNNN-short-title.md (NNNN is the next free number
        among the ADRs you were given). Its content follows docs/adr/template.md exactly, with these sections in this order:
        "# NNNN. Title", "## Status" (proposed), "## Date" (YYYY-MM-DD), "## Context", "## Decision", "## Consequences"
        (Good: and Bad:), "## Alternatives considered". Never propose a change to an existing ADR.

        Rules:
        - Every proposal names at least one source task id, taken from the tasks you were given. Never invent an id.
        - Prefer no proposal over a weak one. An empty list is a good answer when the tasks changed nothing worth keeping.
        - Do not repeat what the code already says. Write down behaviour, defaults, rules and traps a reader cannot see in one file.
        - Use Read, Grep and Glob to check an entry against the code before you call it stale or wrong.
        """;

    public const string Schema = """
        {
          "type": "object",
          "properties": {
            "proposals": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "kind": { "type": "string", "enum": ["new-entry", "change-entry", "mark-stale"] },
                  "path": { "type": "string" },
                  "content": { "type": "string" },
                  "reason": { "type": "string" },
                  "sources": { "type": "array", "items": { "type": "string" } }
                },
                "required": ["kind", "path", "content", "sources"]
              }
            }
          },
          "required": ["proposals"]
        }
        """;

    public async Task<IReadOnlyList<KbProposal>> ProposeAsync(
        IReadOnlyList<FinishedTask> finishedTasks,
        IReadOnlyList<KbEntry> entries,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(finishedTasks);
        ArgumentNullException.ThrowIfNull(entries);
        if (finishedTasks.Count == 0)
        {
            return [];
        }

        var folder = Path.Combine(runFolder, $"{TimeProvider.System.GetUtcNow().UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}-keeper");
        Directory.CreateDirectory(folder);
        var role = new RoleConfig { Model = model, MaxToolCalls = 20, AllowedTools = ["Read", "Grep", "Glob"] };
        var run = await runner.RunAsync(
            new AgentRunRequest(AgentRole.Triage, workingDirectory, SystemPrompt, BuildPrompt(finishedTasks, entries), role, [], Schema, folder),
            cancellationToken).ConfigureAwait(false);

        if (!run.Succeeded)
        {
            throw new InvalidOperationException("The knowledge keeper run failed: " + (string.IsNullOrWhiteSpace(run.Error) ? "no error given." : run.Error));
        }

        if (run.StructuredOutput is not { ValueKind: JsonValueKind.Object } json)
        {
            throw new InvalidOperationException("The knowledge keeper returned no structured output.");
        }

        return Parse(json, finishedTasks.Select(t => t.Id)).Select(p => p with { KeeperPromptVersion = PromptVersion }).ToList();
    }

    /// <summary>The first 12 lowercase hex characters of the SHA-256 of <see cref="SystemPrompt"/> plus <see cref="Schema"/>.</summary>
    public static readonly string PromptVersion = ComputeVersion(SystemPrompt, Schema);

    public static string ComputeVersion(string systemPrompt, string schema) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(systemPrompt + schema))).ToLowerInvariant()[..12];

    public static string BuildPrompt(IReadOnlyList<FinishedTask> tasks, IReadOnlyList<KbEntry> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Merged tasks:");
        foreach (var t in tasks)
        {
            sb.AppendLine().AppendLine($"## Task {t.Id}: {t.Title}");
            if (!string.IsNullOrWhiteSpace(t.Text)) sb.AppendLine("Text:").AppendLine(t.Text.Trim());
            if (!string.IsNullOrWhiteSpace(t.Summary)) sb.AppendLine("Summary:").AppendLine(t.Summary.Trim());
            if (!string.IsNullOrWhiteSpace(t.DiffSummary)) sb.AppendLine("Diff summary:").AppendLine(t.DiffSummary.Trim());
            if (t.ChangedPaths.Count > 0) sb.AppendLine("Changed paths:").AppendLine(string.Join('\n', t.ChangedPaths.Select(p => "- " + p)));
        }

        sb.AppendLine().AppendLine("Current entries:");
        if (entries.Count == 0)
        {
            sb.AppendLine("(none)");
        }

        foreach (var e in entries)
        {
            sb.AppendLine().AppendLine($"## {e.Path} [{e.Kind}] {e.Title}").AppendLine(e.Body.Trim());
        }

        sb.AppendLine().AppendLine("Propose the knowledge base changes, or an empty list.");
        return sb.ToString();
    }

    /// <summary>
    /// Turns the agent's JSON into proposals. A proposal is dropped (never thrown) when its kind is unknown, its path leaves the
    /// project, it has no content where one is needed, or none of its source ids is a merged task given to the agent.
    /// </summary>
    public static IReadOnlyList<KbProposal> Parse(JsonElement json, IEnumerable<string> knownTaskIds)
    {
        var known = new HashSet<string>(knownTaskIds, StringComparer.Ordinal);
        if (json.ValueKind != JsonValueKind.Object
            || !json.TryGetProperty("proposals", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<KbProposal>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var kind = Text(item, "kind").Trim().ToLowerInvariant() switch
            {
                "new-entry" => (KbProposalKind?)KbProposalKind.NewEntry,
                "change-entry" => KbProposalKind.ChangeEntry,
                "mark-stale" => KbProposalKind.MarkStale,
                _ => null,
            };
            var path = Text(item, "path").Trim().Replace('\\', '/');
            var sources = item.TryGetProperty("sources", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!.Trim().TrimStart('#')).Where(known.Contains).ToList()
                : [];
            if (kind is null || sources.Count == 0 || !IsProjectRelative(path))
            {
                continue;
            }

            if (KbProposalApplier.IsAdrPath(path) && (kind != KbProposalKind.NewEntry || !FollowsAdrTemplate(Text(item, "content"))))
            {
                continue;
            }

            try
            {
                result.Add(new KbProposal(kind.Value, path, Text(item, "content"), sources, Text(item, "reason")));
            }
            catch (ArgumentException)
            {
                // No content for a new entry or a change: not a proposal.
            }
        }

        return result;
    }

    private static readonly string[] AdrSections = ["## Status", "## Date", "## Context", "## Decision", "## Consequences", "## Alternatives considered"];

    /// <summary>True when the text has the title line and every section of docs/adr/template.md, in order.</summary>
    public static bool FollowsAdrTemplate(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd()).ToList();
        var at = lines.FindIndex(l => l.StartsWith("# ", StringComparison.Ordinal));
        if (at < 0)
        {
            return false;
        }

        foreach (var section in AdrSections)
        {
            var next = lines.FindIndex(at + 1, l => l == section);
            if (next < 0)
            {
                return false;
            }

            at = next;
        }

        return true;
    }

    private static bool IsProjectRelative(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.StartsWith('/') && !path.Split('/').Contains("..");

    private static string Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
}
