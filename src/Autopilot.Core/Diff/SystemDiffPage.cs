using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Local;

namespace Autopilot.Core.Diff;

/// <summary>One changed area (a component, not a file): what changed and the key code hunks.</summary>
public sealed record DiffArea(string Name, string Description, IReadOnlyList<string> Hunks);

/// <summary>What the explainer agent returns: the content of the page, as plain data.</summary>
public sealed record DiffExplanation(
    string Summary,
    IReadOnlyList<DiffArea> Areas,
    IReadOnlyList<string> CheckByHand,
    IReadOnlyList<string> Risks);

/// <summary>
/// Writes the system diff page of a run: one short, self-contained HTML file that explains a change.
/// An explainer agent (read-only tools, one short run) reads the diff and answers with structured text;
/// this class renders it. All agent text is escaped and URLs are removed, so the page never loads anything.
/// </summary>
public sealed class SystemDiffGenerator(IAgentRunner agent)
{
    public const string FileName = "system-diff.html";

    public const string OutputSchema = """
        {"type":"object","required":["summary","areas","checkByHand","risks"],"properties":{
        "summary":{"type":"string"},
        "areas":{"type":"array","items":{"type":"object","required":["name","description","hunks"],"properties":{
        "name":{"type":"string"},"description":{"type":"string"},"hunks":{"type":"array","items":{"type":"string"}}}}},
        "checkByHand":{"type":"array","items":{"type":"string"}},
        "risks":{"type":"array","items":{"type":"string"}}}}
        """;

    private const string SystemPrompt =
        "You explain a code change to a person who has two minutes. Read the diff (you may read files, never write). " +
        "Answer with: a summary in plain words; the changed areas grouped by component, not by file, each with a short " +
        "description and the key code hunks; what to check by hand; risk notes (what could break, what the tests do and do not cover). " +
        "Be short. Do not include links.";

    /// <summary>
    /// The one small script of the page. It applies a theme the container sends with postMessage and tells the
    /// container the content height, so the frame can grow to fit. It reads nothing else and loads nothing.
    /// </summary>
    public const string Script =
        "(function(){var d=document.documentElement;" +
        "function h(){parent.postMessage({type:'autopilot-diff-height',height:Math.ceil(document.body.getBoundingClientRect().height)},'*');}" +
        "addEventListener('message',function(e){if(e.source!==parent)return;var m=e.data;" +
        "if(m&&m.type==='autopilot-diff-theme'){if(m.theme==='dark'||m.theme==='light'){d.dataset.theme=m.theme;}else{delete d.dataset.theme;}h();}});" +
        "addEventListener('load',h);" +
        "if(window.ResizeObserver){new ResizeObserver(h).observe(document.body);}" +
        "})();";

    /// <summary>The CSP source expression that allows exactly <see cref="Script"/> and no other script.</summary>
    public static string ScriptSource =>
        "'sha256-" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Script))) + "'";

    /// <summary>Where the page of a run is stored.</summary>
    public static string PagePath(string runFolder) => Path.Combine(runFolder, FileName);

    /// <summary>
    /// Asks the explainer about <paramref name="diff"/> and writes the page into <paramref name="runFolder"/>
    /// (out/runs/&lt;id&gt;), replacing an earlier page. Returns the path, or throws when the agent fails.
    /// </summary>
    public async Task<string> GenerateAsync(string runFolder, string title, string diff, RoleConfig role, string workingDirectory, CancellationToken ct)
    {
        Directory.CreateDirectory(runFolder);
        var request = new AgentRunRequest(
            AgentRole.Reviewer, workingDirectory, SystemPrompt,
            $"Change: {title}\n\nDiff:\n{diff}", role, [], OutputSchema, Path.Combine(runFolder, "explainer"));
        var result = await agent.RunAsync(request, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("The explainer failed: " + (result.Error ?? "no reason given"));
        }

        var explanation = Parse(result) ?? throw new InvalidOperationException("The explainer gave no usable answer.");
        var path = PagePath(runFolder);
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(temp, Render(title, explanation), new UTF8Encoding(false), ct).ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
        return path;
    }

    private static DiffExplanation? Parse(AgentRunResult result)
    {
        JsonElement root;
        try
        {
            if (result.StructuredOutput is { } structured)
            {
                root = structured;
            }
            else
            {
                root = JsonDocument.Parse(result.ResultText).RootElement.Clone();
            }
        }
        catch (JsonException)
        {
            return null;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var areas = new List<DiffArea>();
        if (root.TryGetProperty("areas", out var a) && a.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in a.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object))
            {
                areas.Add(new DiffArea(Text(item, "name"), Text(item, "description"), Strings(item, "hunks")));
            }
        }

        return new DiffExplanation(Text(root, "summary"), areas, Strings(root, "checkByHand"), Strings(root, "risks"));
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static List<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String).Select(i => i.GetString() ?? string.Empty).ToList()
            : [];

    /// <summary>Escapes text and removes anything that could make the page fetch or link to something.</summary>
    private static string Safe(string text)
    {
        var cleaned = Regex.Replace(text, @"(?i)\b[a-z][a-z0-9+.\-]*://", string.Empty);
        cleaned = Regex.Replace(cleaned, @"(?i)@import", "@ import");
        return WebUtility.HtmlEncode(cleaned);
    }

    public static string Render(string title, DiffExplanation x)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\">")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
          .Append("<title>System diff: ").Append(Safe(title)).Append("</title><style>").Append(Css).Append("</style></head><body><main>\n");
        sb.Append("<h1>System diff</h1><p class=\"muted\">").Append(Safe(title)).Append("</p>\n");
        sb.Append("<section id=\"summary\"><h2>Summary</h2><p>").Append(Safe(x.Summary)).Append("</p></section>\n");

        sb.Append("<section id=\"areas\"><h2>Changed areas</h2><ul>");
        foreach (var area in x.Areas)
        {
            sb.Append("<li><strong>").Append(Safe(area.Name)).Append("</strong>: ").Append(Safe(area.Description)).Append("</li>");
        }

        sb.Append("</ul></section>\n");
        List("check", "What to check by hand", x.CheckByHand, sb);
        List("risks", "Risk notes", x.Risks, sb);

        sb.Append("<section id=\"details\"><h2>Details</h2>");
        foreach (var area in x.Areas)
        {
            sb.Append("<details><summary>").Append(Safe(area.Name)).Append("</summary>");
            foreach (var hunk in area.Hunks)
            {
                sb.Append("<pre><code>").Append(Safe(hunk)).Append("</code></pre>");
            }

            sb.Append("</details>");
        }

        sb.Append("</section>\n</main><script>").Append(Script).Append("</script></body></html>\n");
        return sb.ToString();
    }

    private static void List(string id, string heading, IReadOnlyList<string> items, StringBuilder sb)
    {
        sb.Append("<section id=\"").Append(id).Append("\"><h2>").Append(heading).Append("</h2><ul>");
        foreach (var item in items)
        {
            sb.Append("<li>").Append(Safe(item)).Append("</li>");
        }

        sb.Append("</ul></section>\n");
    }

    private const string Css =
        ":root{--bg:#ffffff;--fg:#1f2328;--muted:#656d76;--border:#d0d7de;--code-bg:#f6f8fa;--accent:#0969da}" +
        "@media (prefers-color-scheme:dark){:root:not([data-theme=light]){--bg:#0d1117;--fg:#e6edf3;--muted:#8b949e;--border:#30363d;--code-bg:#161b22;--accent:#58a6ff}}" +
        ":root[data-theme=dark]{--bg:#0d1117;--fg:#e6edf3;--muted:#8b949e;--border:#30363d;--code-bg:#161b22;--accent:#58a6ff}" +
        "body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.5 system-ui,sans-serif}" +
        "main{max-width:50rem;margin:0 auto;padding:1.5rem}h1,h2{line-height:1.2}h2{border-bottom:1px solid var(--border);padding-bottom:.25rem}" +
        ".muted{color:var(--muted)}details{border:1px solid var(--border);border-radius:6px;padding:.5rem .75rem;margin:.5rem 0}" +
        "summary{cursor:pointer;color:var(--accent);font-weight:600}pre{background:var(--code-bg);padding:.75rem;border-radius:6px;overflow:auto}" +
        "code{font-family:ui-monospace,Consolas,monospace;font-size:13px}";
}
