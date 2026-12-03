using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Autopilot.Core.Net;

namespace Autopilot.Core.Tools;

/// <summary>
/// A minimal GitHub connector for feedback issues: github_issue_create and github_issue_add_labels, both write tier,
/// so they stay disabled until a project enables them. The token is never stored in config: the connector holds
/// only the name of an environment variable and reads the token from it on each call. The token is never put in
/// tool output or exception messages.
/// </summary>
public sealed class GitHubToolConnector : IToolConnector
{
    public const string CreateIssueTool = "github_issue_create";
    public const string AddLabelsTool = "github_issue_add_labels";
    private const int MaxErrorBodyChars = 300;

    private readonly string _owner;
    private readonly string _repo;
    private readonly string _tokenEnvVar;
    private readonly HttpClient _http;
    private readonly Func<string, string?> _readEnv;

    /// <param name="owner">The repository owner (user or organisation).</param>
    /// <param name="repo">The repository name.</param>
    /// <param name="tokenEnvVar">The name of the environment variable that holds the GitHub token.</param>
    /// <param name="http">The HTTP client; its BaseAddress is used when set, else https://api.github.com/. Build it with <see cref="OutboundHostGuard.NoRedirectHandler"/>: a client that follows redirects itself would resend the token before the connector sees the 3xx answer.</param>
    /// <param name="readEnv">Reads an environment variable; <see cref="Environment.GetEnvironmentVariable(string)"/> when null.</param>
    public GitHubToolConnector(string owner, string repo, string tokenEnvVar, HttpClient http, Func<string, string?>? readEnv = null)
    {
        if (string.IsNullOrWhiteSpace(owner)) throw new ArgumentException("A GitHub owner is needed.", nameof(owner));
        if (string.IsNullOrWhiteSpace(repo)) throw new ArgumentException("A GitHub repository name is needed.", nameof(repo));
        if (string.IsNullOrWhiteSpace(tokenEnvVar))
            throw new ArgumentException("The name of the environment variable with the GitHub token is needed.", nameof(tokenEnvVar));
        _owner = owner;
        _repo = repo;
        _tokenEnvVar = tokenEnvVar;
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _readEnv = readEnv ?? Environment.GetEnvironmentVariable;
    }

    public string Name => "github";

    public void Register(ToolRegistry registry)
    {
        registry.Add(new ToolDefinition(
            CreateIssueTool, "Create a GitHub issue in the configured repository from a confirmed feedback report.",
            Schema("""{"type":"object","properties":{"title":{"type":"string"},"body":{"type":"string"},"labels":{"type":"array","items":{"type":"string"}}},"required":["title"]}"""),
            Schema("""{"type":"object","properties":{"number":{"type":"integer"},"url":{"type":"string"}}}"""),
            ToolTier.Write, CreateIssueAsync));

        registry.Add(new ToolDefinition(
            AddLabelsTool, "Add labels to an existing GitHub issue in the configured repository.",
            Schema("""{"type":"object","properties":{"number":{"type":"integer"},"labels":{"type":"array","items":{"type":"string"}}},"required":["number","labels"]}"""),
            Schema("""{"type":"object","properties":{"number":{"type":"integer"},"labels":{"type":"array","items":{"type":"string"}}}}"""),
            ToolTier.Write, AddLabelsAsync));
    }

    private static JsonNode Schema(string json) => JsonNode.Parse(json)!;

    private async Task<JsonNode?> CreateIssueAsync(JsonNode? input, CancellationToken ct)
    {
        var title = Str(input, "title");
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException($"{CreateIssueTool} needs a title.");
        var body = new JsonObject { ["title"] = title };
        if (Str(input, "body") is { } text) body["body"] = text;
        var labels = Labels(input);
        if (labels.Count > 0) body["labels"] = ToArray(labels);

        var response = await SendAsync($"repos/{Esc(_owner)}/{Esc(_repo)}/issues", body, ct).ConfigureAwait(false);
        if (response?["number"] is not JsonValue n || !n.TryGetValue<int>(out var number))
            throw new InvalidOperationException("GitHub created the issue but the response has no issue number.");
        return new JsonObject { ["number"] = number, ["url"] = Str(response, "html_url") ?? Str(response, "url") };
    }

    private async Task<JsonNode?> AddLabelsAsync(JsonNode? input, CancellationToken ct)
    {
        if (input?["number"] is not JsonValue n || !n.TryGetValue<int>(out var number) || number <= 0)
            throw new ArgumentException($"{AddLabelsTool} needs a positive issue number.");
        var labels = Labels(input);
        if (labels.Count == 0) throw new ArgumentException($"{AddLabelsTool} needs at least one label.");

        var response = await SendAsync($"repos/{Esc(_owner)}/{Esc(_repo)}/issues/{number}/labels",
            new JsonObject { ["labels"] = ToArray(labels) }, ct).ConfigureAwait(false);
        var applied = response is JsonArray array
            ? array.Select(l => Str(l, "name")).Where(s => s is not null).Select(s => s!).ToList()
            : labels;
        return new JsonObject { ["number"] = number, ["labels"] = ToArray(applied) };
    }

    private async Task<JsonNode?> SendAsync(string path, JsonObject body, CancellationToken ct)
    {
        // Read at call time so a rotated token takes effect and nothing secret is kept in memory longer than a call.
        var token = _readEnv(_tokenEnvVar);
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException(
                $"The GitHub token environment variable '{_tokenEnvVar}' is not set or is empty. Set it before using the GitHub tools.");

        var baseAddress = _http.BaseAddress ?? new Uri("https://api.github.com/");
        var target = new Uri(baseAddress, path);
        // The token goes only to api.github.com or the host of the configured base address; checked before the request exists.
        OutboundHostGuard.EnsureAllowed(target, "GitHub token", "api.github.com", _http.BaseAddress?.Host);
        using var request = new HttpRequestMessage(HttpMethod.Post, target);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("autopilot", "1.0"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        OutboundHostGuard.EnsureNotRedirected(response, "GitHub token");
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var detail = text.Replace(token, "***", StringComparison.Ordinal);
            if (detail.Length > MaxErrorBodyChars) detail = detail[..MaxErrorBodyChars];
            throw new HttpRequestException(
                $"GitHub returned {(int)response.StatusCode} ({response.StatusCode}) for POST /{path}. {detail}".TrimEnd(),
                null, response.StatusCode);
        }

        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new InvalidOperationException($"GitHub returned a response for POST /{path} that is not JSON.");
        }
    }

    private static List<string> Labels(JsonNode? input) =>
        input?["labels"] is JsonArray a
            ? a.Select(l => l is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList()
            : [];

    private static JsonArray ToArray(IEnumerable<string> values) =>
        new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private static string Esc(string segment) => Uri.EscapeDataString(segment);

    private static string? Str(JsonNode? input, string name) =>
        input is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
