using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Net;

namespace Autopilot.Core.Intake;

/// <summary>One acceptance test of a source task.</summary>
public sealed record SourceAcceptance
{
    public int Number { get; init; }

    public string Text { get; init; } = string.Empty;
}

/// <summary>A task as the source lists it (the contract of ADR 0261).</summary>
public sealed record SourceTask
{
    public string Id { get; init; } = string.Empty;

    public int Number { get; init; }

    public string Title { get; init; } = string.Empty;

    public string? Body { get; init; }

    public IReadOnlyList<SourceAcceptance>? Acceptance { get; init; }

    public IReadOnlyList<string>? Labels { get; init; }

    public IReadOnlyList<string>? DependsOn { get; init; }

    public string? Url { get; init; }

    public string? UpdatedAt { get; init; }

    /// <summary>In the claimed list: a person took the task back.</summary>
    public bool Withdrawn { get; init; }

    /// <summary>In the claimed list: the comments people wrote since the <c>after</c> cursor, oldest first.</summary>
    public IReadOnlyList<SourceComment>? Comments { get; init; }
}

/// <summary>A comment a person wrote on a claimed task in the source. <see cref="Id"/> (else <see cref="At"/>) is the cursor.</summary>
public sealed record SourceComment
{
    public string? Id { get; init; }

    public string? Author { get; init; }

    public string Body { get; init; } = string.Empty;

    public string? At { get; init; }

    /// <summary>The value to send as <c>?after=</c> to read only what follows this comment.</summary>
    public string? Cursor => !string.IsNullOrWhiteSpace(Id) ? Id!.Trim() : string.IsNullOrWhiteSpace(At) ? null : At!.Trim();
}

/// <summary>A task the tool itself raises in the source (<c>POST /projects/{project}/tasks</c>).</summary>
public sealed record SourceNewTask(string Title, string? Body, IReadOnlyList<SourceAcceptance> Acceptance, SourceParent? Parent, string? Reason);

/// <summary>The parent of a new task: the source's id and the title.</summary>
public sealed record SourceParent(string Id, string? Title);

/// <summary>The answer to a create: <see cref="Offered"/> is false when the source has no such call (404, 405 or 501).</summary>
public sealed record SourceCreateResult(bool Offered, string? Id, string? Url);

/// <summary>The answer to a claim: 200 won, 409 held by another runner. Anything else is an exception.</summary>
public sealed record ClaimResult(bool Won, string? LeaseUntil, string? ClaimedBy);

/// <summary>
/// The HTTP client of the task source (ADR 0261). Every call sends <c>Authorization: Bearer &lt;token&gt;</c> with the token
/// read, at the time of the call, from the environment variable named in <c>intake.http.tokenEnvVar</c>. The token is
/// never stored and never put into a message or an exception text.
/// </summary>
public sealed class HttpTaskSourceClient(HttpClient http, HttpIntakeConfig config, Func<string, string?>? env = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The largest answer read from the source. A larger one is refused, so a source cannot fill the memory or the task store.</summary>
    public const int MaxResponseBytes = 5 * 1024 * 1024;

    /// <summary>The time one call may take, the answer's body included.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    // One handler for every client, with no redirects: a redirect would send the token to another host.
    private static readonly HttpClient Shared = new(OutboundHostGuard.NoRedirectHandler()) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    private readonly Func<string, string?> _env = env ?? Environment.GetEnvironmentVariable;

    public static HttpTaskSourceClient Create(HttpIntakeConfig config) => new(Shared, config);

    /// <summary><c>GET /projects/{project}/tasks?state=ready&amp;runner={runner}</c>.</summary>
    public async Task<IReadOnlyList<SourceTask>> ListReadyAsync(CancellationToken ct)
    {
        var path = $"/projects/{Escape(config.Project)}/tasks?state=ready&runner={Escape(config.Runner)}";
        return await ListAsync(path, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SourceTask>> ListAsync(string path, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        if (response.Status != HttpStatusCode.OK)
        {
            throw Failure("GET", path, response);
        }

        using var document = JsonDocument.Parse(response.Body);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("tasks", out var inner))
        {
            root = inner;
        }

        return root.ValueKind == JsonValueKind.Array
            ? ReadItems(root)
            : throw new IntakeReadException("The task source answered with something that is not a list of tasks.");
    }

    /// <summary>The largest task number taken from the source, so that the numbers that follow it still fit.</summary>
    public const int MaxTaskNumber = 1_000_000_000;

    /// <summary>Gets one line for each item of a list that is left out because it cannot be used.</summary>
    public Action<string>? Skipped { get; set; }

    // One bad item is left out; the rest of the list is used.
    private List<SourceTask> ReadItems(JsonElement array)
    {
        var tasks = new List<SourceTask>();
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            index++;
            SourceTask? task = null;
            try
            {
                task = element.ValueKind == JsonValueKind.Object ? element.Deserialize<SourceTask>(Json) : null;
            }
            catch (JsonException)
            {
                // Said below.
            }

            var id = task?.Id?.Trim();
            var problem = task is null ? "is not a task"
                : string.IsNullOrEmpty(id) || id is "." or ".." ? "has no id that can be used"
                : task.Acceptance?.Any(a => a is null) == true || task.DependsOn?.Any(d => d is null) == true ? "has an empty entry in a list"
                : null;
            if (problem is not null)
            {
                Skipped?.Invoke(string.Create(CultureInfo.InvariantCulture, $"Item {index} of the source's list {problem} and was left out."));
                continue;
            }

            tasks.Add(task! with { Comments = task.Comments?.Where(c => c?.Body is not null).ToList() });
        }

        return tasks;
    }

    /// <summary><c>POST /tasks/{id}/claim</c>. Repeating it renews the lease.</summary>
    public async Task<ClaimResult> ClaimAsync(string id, CancellationToken ct)
    {
        var path = $"/tasks/{Escape(id)}/claim";
        var response = await SendAsync(HttpMethod.Post, path, new { runner = config.Runner, leaseSeconds = config.LeaseSeconds }, ct).ConfigureAwait(false);
        var body = ReadObject(response.Body);
        return response.Status switch
        {
            HttpStatusCode.OK => new ClaimResult(true, Text(body, "leaseUntil"), null),
            HttpStatusCode.Conflict => new ClaimResult(false, null, Text(body, "claimedBy")),
            _ => throw Failure("POST", path, response),
        };
    }

    /// <summary><c>GET /projects/{project}/tasks?state=claimed&amp;runner={runner}[&amp;after={cursor}]</c>: what this runner holds, with <c>withdrawn</c>.</summary>
    public async Task<IReadOnlyList<SourceTask>> ListClaimedAsync(string? after, CancellationToken ct)
    {
        var path = $"/projects/{Escape(config.Project)}/tasks?state=claimed&runner={Escape(config.Runner)}"
            + (string.IsNullOrWhiteSpace(after) ? string.Empty : "&after=" + Escape(after));
        return await ListAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>The name (never the value) of the variable the token is read from.</summary>
    public string TokenEnvVar => config.TokenEnvVar?.Trim() ?? string.Empty;

    /// <summary>The lease length in seconds this client asks for; leases are renewed several times within it.</summary>
    public int LeaseSeconds => config.LeaseSeconds;

    /// <summary>The runner name of this client's settings, sent in events and comments.</summary>
    public string Runner => config.Runner?.Trim() ?? string.Empty;

    /// <summary><c>POST /tasks/{id}/events</c>. False on 409: this runner does not hold the claim, so the event can never be accepted.</summary>
    public Task<bool> PostEventAsync(string id, object payload, CancellationToken ct) => PostAcceptedAsync($"/tasks/{Escape(id)}/events", payload, ct);

    /// <summary><c>POST /tasks/{id}/comments</c>. False on 409.</summary>
    public Task<bool> PostCommentAsync(string id, string idempotencyKey, string body, CancellationToken ct) =>
        PostAcceptedAsync($"/tasks/{Escape(id)}/comments", new { idempotencyKey, author = Runner, body }, ct);

    private async Task<bool> PostAcceptedAsync(string path, object payload, CancellationToken ct)
    {
        var response = await SendAsync(HttpMethod.Post, path, payload, ct).ConfigureAwait(false);
        if (response.Status == HttpStatusCode.Conflict)
        {
            return false;
        }

        return response.IsSuccess ? true : throw Failure("POST", path, response);
    }

    /// <summary>
    /// <c>POST /projects/{project}/tasks</c>: a task the tool itself raises. The source decides whether a person must confirm it.
    /// A source without the call answers 404, 405 or 501: <see cref="SourceCreateResult.Offered"/> is then false.
    /// </summary>
    public async Task<SourceCreateResult> CreateTaskAsync(SourceNewTask task, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        var path = $"/projects/{Escape(config.Project)}/tasks";
        var payload = new
        {
            title = task.Title,
            body = task.Body,
            acceptance = task.Acceptance.Select(a => new { number = a.Number, text = a.Text }),
            parent = task.Parent is { } p ? new { id = p.Id, title = p.Title } : null,
            reason = task.Reason,
        };
        var response = await SendAsync(HttpMethod.Post, path, payload, ct).ConfigureAwait(false);
        if (response.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
        {
            return new SourceCreateResult(false, null, null);
        }

        if (!response.IsSuccess)
        {
            throw Failure("POST", path, response);
        }

        var body = ReadObject(response.Body);
        return new SourceCreateResult(true, Text(body, "id"), Text(body, "url"));
    }

    /// <summary><c>POST /tasks/{id}/release</c>: gives a claim back.</summary>
    public async Task ReleaseAsync(string id, string reason, CancellationToken ct)
    {
        var path = $"/tasks/{Escape(id)}/release";
        var response = await SendAsync(HttpMethod.Post, path, new { runner = config.Runner, reason }, ct).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            throw Failure("POST", path, response);
        }
    }

    private readonly record struct Answer(HttpStatusCode Status, string Body)
    {
        public bool IsSuccess => (int)Status is >= 200 and < 300;
    }

    private async Task<Answer> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var name = config.TokenEnvVar?.Trim();
        if (!HttpIntakeConfig.IsTokenEnvVar(name))
        {
            throw new IntakeReadException($"intake.http.tokenEnvVar must name a variable that starts with {HttpIntakeConfig.TokenEnvVarPrefix}; nothing was sent.");
        }

        var token = _env(name!);
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new IntakeReadException($"The environment variable {name} holds no token.");
        }

        var uri = new Uri(config.Url!.Trim().TrimEnd('/') + path, UriKind.Absolute);
        OutboundHostGuard.EnsureAllowed(uri, name!, new Uri(config.Url.Trim()).Host); // https only, except loopback
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token.Trim());
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, Json), Encoding.UTF8, "application/json");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CallTimeout);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        OutboundHostGuard.EnsureNotRedirected(response, name!);
        return new Answer(response.StatusCode, await ReadCappedAsync(response.Content, limit.Token).ConfigureAwait(false));
    }

    private static async Task<string> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw new IntakeReadException(string.Create(CultureInfo.InvariantCulture, $"The answer of the task source is larger than {MaxResponseBytes / (1024 * 1024)} MiB; it was not read."));
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static JsonElement? ReadObject(string text)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement? element, string name) =>
        element is { } e && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The text names the call and the status only: never a header, the token or the answer's body.
    private static IntakeReadException Failure(string method, string path, Answer response) =>
        new SourceStatusException((int)response.Status, string.Create(CultureInfo.InvariantCulture, $"The task source answered {(int)response.Status} to {method} {path.Split('?')[0]}."));

    private static string Escape(string? value) => Uri.EscapeDataString(value?.Trim() ?? string.Empty);
}

/// <summary>The task source answered with a status that is not a success. A 4xx other than 408 and 429 is a refusal of this one call.</summary>
public sealed class SourceStatusException(int status, string message) : IntakeReadException(message)
{
    public int Status { get; } = status;

    public bool IsRefusal => Status is >= 400 and < 500 and not 408 and not 429;
}
