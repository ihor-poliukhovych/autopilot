using System.Text;
using System.Text.Json;
using Autopilot.Core.Knowledge;

namespace Autopilot.Core.Onboarding;

/// <summary>
/// One kind of knowledge proposal the onboarding analyst may write: the id the agent uses, the entry it becomes,
/// and what the prompt asks for.
/// </summary>
public sealed record OnboardingProposalKind(
    string Id,
    string Title,
    string EntryKind,
    string TargetPath,
    string Ask,
    bool Always = false,
    IReadOnlyList<string>? Roles = null);

/// <summary>The fixed set of proposal kinds the onboarding analyst produces.</summary>
public static class OnboardingProposalKinds
{
    public static readonly OnboardingProposalKind CodeStyle = new(
        "code-style-rule", "Code style", "rule","docs/knowledge/rules/code-style.md",
        "The code style the repository actually follows: naming, formatting, file layout, error handling, linters and type checks in use.",
        Always: true, Roles: ["implementer", "reviewer"]);

    public static readonly OnboardingProposalKind ArchitectureOverview = new(
        "architecture-overview", "Architecture overview", "context", "docs/knowledge/context/architecture-overview.md",
        "The main parts of the system, how they depend on each other, and where each kind of code lives.");

    public static readonly OnboardingProposalKind TestingApproach = new(
        "testing-approach", "Testing approach", "context", "docs/knowledge/context/testing-approach.md",
        "The test frameworks, where tests live, how they are named, the fakes and fixtures in use, and how to run them.");

    public static readonly OnboardingProposalKind BuildAndRun = new(
        "build-and-run", "Build and run", KbKinds.Note, "docs/knowledge/notes/build-and-run.md",
        "The exact commands to restore, build, test and run the project, with the tools and versions they need.");

    public static readonly OnboardingProposalKind AddComponent = new(
        "skill-add-component", "Add a component", "skill", "docs/knowledge/skills/add-component.md",
        "Steps to add a new component (module, class, UI component) the way existing ones are added.");

    public static readonly OnboardingProposalKind AddEndpoint = new(
        "skill-add-endpoint", "Add an endpoint", "skill", "docs/knowledge/skills/add-endpoint.md",
        "Steps to add a new endpoint (HTTP route, command, handler) the way existing ones are added.");

    public static readonly OnboardingProposalKind AddTest = new(
        "skill-add-test", "Add a test", "skill", "docs/knowledge/skills/add-test.md",
        "Steps to add a new test the way existing tests are written.");

    public static IReadOnlyList<OnboardingProposalKind> All { get; } =
        [CodeStyle, ArchitectureOverview, TestingApproach, BuildAndRun, AddComponent, AddEndpoint, AddTest];

    public static OnboardingProposalKind? Find(string? id) =>
        All.FirstOrDefault(k => string.Equals(k.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Agent output that cannot be turned into proposals. The message says what is wrong.</summary>
public sealed class ProposalParseException(string message) : FormatException(message);

/// <summary>
/// Parses the onboarding analyst's JSON output into proposals. All or nothing: any bad item rejects the whole output.
/// </summary>
public static class ProposalsParser
{
    public static IReadOnlyList<AnalystProposal> Parse(string? output, int step = 1, int tokensAtProduction = 0)
    {
        var json = ExtractJson(output);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException e)
        {
            throw new ProposalParseException($"Analyst output is not valid JSON: {e.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("proposals", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                throw new ProposalParseException("Analyst output must be a JSON object with a \"proposals\" array.");
            }

            var result = new List<AnalystProposal>();
            var index = 0;
            foreach (var item in list.EnumerateArray())
            {
                result.Add(ParseItem(item, index++, step, tokensAtProduction));
            }

            return result;
        }
    }

    private static AnalystProposal ParseItem(JsonElement item, int index, int step, int tokens)
    {
        var where = $"Proposal {index + 1}";
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new ProposalParseException($"{where} is not a JSON object.");
        }

        var kindId = Text(item, "kind");
        if (kindId is null)
        {
            throw new ProposalParseException($"{where} has no \"kind\".");
        }

        var kind = OnboardingProposalKinds.Find(kindId)
            ?? throw new ProposalParseException(
                $"{where} has unknown kind '{kindId}'. Allowed: {string.Join(", ", OnboardingProposalKinds.All.Select(k => k.Id))}.");
        where = $"{where} ({kind.Id})";

        var body = Text(item, "body") ?? throw new ProposalParseException($"{where} has no \"body\".");
        var files = Strings(item, "files", where);
        var facts = Strings(item, "facts", where);
        if (files.Count == 0)
        {
            throw new ProposalParseException($"{where} cites no files; every proposal must cite the files it is based on.");
        }

        if (facts.Count == 0)
        {
            throw new ProposalParseException($"{where} cites no facts; every proposal must cite the facts it is based on.");
        }

        var title = Text(item, "title") ?? kind.Title;
        var reason = Text(item, "reason") ?? "";
        var proposal = new KbProposal(KbProposalKind.NewEntry, kind.TargetPath, EntryText(kind, title, body), [kind.Id], reason);
        return new AnalystProposal(proposal, files, facts, step, tokens, Strings(item, "conflicts", where));
    }

    /// <summary>The entry text with front matter; a Code style rule is marked always for the implementer and reviewer.</summary>
    public static string EntryText(OnboardingProposalKind kind, string title, string body)
    {
        var sb = new StringBuilder();
        sb.Append("---\n");
        sb.Append("title: ").Append(title.Replace('\n', ' ').Trim()).Append('\n');
        sb.Append("kind: ").Append(kind.EntryKind).Append('\n');
        sb.Append("tags: [onboarding]\n");
        if (kind.Always)
        {
            sb.Append("always: true\n");
        }

        if (kind.Roles is { Count: > 0 } roles)
        {
            sb.Append("roles: [").Append(string.Join(", ", roles)).Append("]\n");
        }

        sb.Append("---\n\n");
        sb.Append(body.Replace("\r\n", "\n").Trim()).Append('\n');
        return sb.ToString();
    }

    private static string ExtractJson(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            throw new ProposalParseException("Analyst output is empty; expected a JSON object with a \"proposals\" array.");
        }

        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start < 0 || end < start)
        {
            throw new ProposalParseException("Analyst output contains no JSON object; expected a JSON object with a \"proposals\" array.");
        }

        return output[start..(end + 1)];
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim()
            : null;

    private static List<string> Strings(JsonElement item, string name, string where)
    {
        if (!item.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null)
        {
            return [];
        }

        if (v.ValueKind != JsonValueKind.Array)
        {
            throw new ProposalParseException($"{where}: \"{name}\" must be an array of strings.");
        }

        var list = new List<string>();
        foreach (var e in v.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.String)
            {
                throw new ProposalParseException($"{where}: \"{name}\" must be an array of strings.");
            }

            var s = e.GetString()!.Trim();
            if (s.Length > 0 && !list.Contains(s, StringComparer.Ordinal))
            {
                list.Add(s);
            }
        }

        return list;
    }
}
