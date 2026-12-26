using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Net;

/// <summary>The outcome of reading one link: its text, or the reason it was not read. Exactly one of the two is set.</summary>
public sealed record LinkRead(Uri Url, string? Content, string? Problem)
{
    public bool Read => Content is not null;

    /// <summary>True when only the first part of the page text goes into the prompt, because of the limit.</summary>
    public bool Cut { get; init; }
}

/// <summary>
/// ADR 0275. Autopilot's own code reads a link of a task before triage; the agent gets no web tool. Only an exact trusted host is
/// opened, over https, without credentials in the address, never at a private, loopback or link-local address, and a redirect is
/// followed only to another trusted host. A page that needs sign-in, answers 4xx/5xx, is too large or is slow is reported, not guessed at.
/// Only the default https port is opened. Any failure of a read is a reason in the result; only the caller's cancellation is thrown.
/// </summary>
public sealed partial class LinkReader(
    HttpMessageHandler? handler = null,
    Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
    int maxBytes = LinkReader.DefaultMaxBytes,
    TimeSpan? timeout = null)
{
    public const int DefaultMaxBytes = 200_000;

    /// <summary>How many links of one task are opened; the others are named as not read.</summary>
    public const int MaxLinksRead = 5;
    private const int MaxRedirects = 5;
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(20);

    // An IPv6 literal in brackets is matched too, so that it can be named as not read.
    [GeneratedRegex(@"https?://(?:[^\s<>""'`\]\[/?#@]*@)?(?:\[[0-9a-f:.]+\])?[^\s<>""'`\]\[]*", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"(?<=://)[^/?#\s]*@")]
    private static partial Regex UserInfoInText();

    [GeneratedRegex(@"[ \t\r\n]+")]
    private static partial Regex Spaces();

    /// <summary>The http and https links in the text, once each, in the order they appear.</summary>
    public static IReadOnlyList<Uri> Extract(string? text)
    {
        var found = new List<Uri>();
        foreach (Match match in LinkPattern().Matches(text ?? string.Empty))
        {
            var raw = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', '}', '*', '_');
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0
                && !found.Any(u => u.AbsoluteUri == uri.AbsoluteUri))
            {
                found.Add(uri);
            }
        }

        return found;
    }

    /// <summary>
    /// The reason a link may never be opened by its form alone (not https, credentials in the address, another port, an address
    /// instead of a host name, a name of this computer or the local network), or null. Such a link is not asked about: trust could not make it readable.
    /// </summary>
    public static string? Refusal(Uri url)
    {
        if (url.Scheme != Uri.UriSchemeHttps)
        {
            return "only https links are opened";
        }

        if (url.UserInfo.Length > 0)
        {
            return "the address has credentials in it";
        }

        if (!url.IsDefaultPort)
        {
            return "only the default https port is opened";
        }

        if (TrustedSiteStore.Normalize(url.IdnHost) is not { } host)
        {
            return $"{url.IdnHost} is not a host name that can be trusted";
        }

        return host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal)
            ? $"{host} is a local name"
            : null;
    }

    /// <summary>The address without user info, which can hold a password: the only form that goes into a reason, a prompt or a log.</summary>
    public static Uri WithoutUserInfo(Uri url) =>
        url.UserInfo.Length == 0 ? url : new UriBuilder(url) { UserName = string.Empty, Password = string.Empty }.Uri;

    /// <summary>The text with the user info of every address in it removed.</summary>
    public static string WithoutUserInfo(string text) => UserInfoInText().Replace(text, string.Empty);

    /// <summary>False for a loopback, private, link-local, unspecified, multicast or otherwise internal address (the check of <c>WebFetch</c>).</summary>
    public static bool IsPublic(IPAddress address) => ToolPolicyEvaluator.IsPublicAddress(address);

    /// <summary>Reads the link. <paramref name="isTrusted"/> is asked for the host of the link and of every redirect target.</summary>
    public async Task<LinkRead> ReadAsync(Uri url, Func<string, bool> isTrusted, CancellationToken ct)
    {
        using var client = new HttpClient(handler ?? Default(resolve ?? DefaultResolve), disposeHandler: handler is null) { Timeout = Timeout.InfiniteTimeSpan };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        var current = url;
        try
        {
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                if (Refusal(current) is { } refused)
                {
                    return Failed(url, hop == 0 ? refused : $"a redirect led to {current.Host}, and {refused}");
                }

                if (!isTrusted(current.IdnHost))
                {
                    return Failed(url, hop == 0 ? $"{current.Host} is not a trusted site" : $"it redirects to {current.Host}, which is not a trusted site; the redirect was not followed");
                }

                if (await PrivateAddressAsync(current.Host, limit.Token).ConfigureAwait(false) is { } address)
                {
                    return Failed(url, $"{current.Host} resolves to a private, loopback or link-local address ({address})");
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                var code = (int)response.StatusCode;
                if (code is >= 300 and < 400)
                {
                    if (response.Headers.Location is not { } location)
                    {
                        return Failed(url, $"the page redirects ({code}) without an address");
                    }

                    current = location.IsAbsoluteUri ? location : new Uri(current, location);
                    continue;
                }

                if (code is 401 or 403 or 407)
                {
                    return Failed(url, $"the page needs a sign-in or refuses access (status {code})");
                }

                if (code >= 400)
                {
                    return Failed(url, code == 404 ? "the page was not found (status 404)" : $"the page answered with status {code}");
                }

                return await ReadBodyAsync(url, response, limit.Token).ConfigureAwait(false);
            }

            return Failed(url, $"more than {MaxRedirects} redirects");
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OperationCanceledException)
        {
            throw new OperationCanceledException("The read was cancelled.", ex, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(url, $"the page did not answer within {(int)_timeout.TotalSeconds} seconds (timeout)");
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or IOException)
        {
            return Failed(url, $"the request failed: {ex.Message}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Fail closed: whatever else goes wrong, the link is not read and triage goes on. The message could quote the address.
            return Failed(url, $"the request failed ({ex.GetType().Name})");
        }
    }

    private async Task<LinkRead> ReadBodyAsync(Uri url, HttpResponseMessage response, CancellationToken ct)
    {
        var type = response.Content.Headers.ContentType?.MediaType ?? "text/plain";
        if (!(type.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || type.Contains("json", StringComparison.OrdinalIgnoreCase)
            || type.Contains("xml", StringComparison.OrdinalIgnoreCase)))
        {
            return Failed(url, $"the page is not text ({type})");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[maxBytes + 1];
        var total = 0;
        while (total < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            total += count;
        }

        if (total > maxBytes)
        {
            return Failed(url, $"the page is too large (more than {maxBytes} bytes)");
        }

        var text = Encoding.UTF8.GetString(buffer, 0, total);
        if (type.Contains("html", StringComparison.OrdinalIgnoreCase))
        {
            text = WebUtility.HtmlDecode(StripHtml(text));
        }

        text = Spaces().Replace(text, " ").Trim();
        return text.Length == 0 ? Failed(url, "the page has no text") : new LinkRead(url, text, null);
    }

    // The text without tags, comments, scripts and styles. One pass, so a hostile page cannot make it slow (no backtracking).
    // A comment, script or style that is not closed hides the rest of the page, as in a browser.
    private static string StripHtml(string html)
    {
        var text = new StringBuilder(html.Length);
        var at = 0;
        while (at < html.Length)
        {
            var open = html.IndexOf('<', at);
            if (open < 0)
            {
                break;
            }

            text.Append(html, at, open - at);
            if (string.CompareOrdinal(html, open, "<!--", 0, 4) == 0)
            {
                var end = html.IndexOf("-->", open + 4, StringComparison.Ordinal);
                at = end < 0 ? html.Length : end + 3;
            }
            else if (HiddenElement(html, open) is { } name)
            {
                at = AfterClosingTag(html, open, name);
            }
            else
            {
                var end = html.IndexOf('>', open + 1);
                if (end < 0)
                {
                    at = open;
                    break;
                }

                at = end + 1;
            }

            text.Append(' ');
        }

        return text.Append(html, at, html.Length - at).ToString();
    }

    private static string? HiddenElement(string html, int open)
    {
        foreach (var name in (ReadOnlySpan<string>)["script", "style"])
        {
            var after = open + 1 + name.Length;
            if (after < html.Length && string.Compare(html, open + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                && !char.IsLetterOrDigit(html[after]) && html[after] != '_')
            {
                return name;
            }
        }

        return null;
    }

    private static int AfterClosingTag(string html, int from, string name)
    {
        var closing = "</" + name;
        for (var at = html.IndexOf(closing, from, StringComparison.OrdinalIgnoreCase); at >= 0; at = html.IndexOf(closing, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + closing.Length;
            while (end < html.Length && char.IsWhiteSpace(html[end]))
            {
                end++;
            }

            if (end < html.Length && html[end] == '>')
            {
                return end + 1;
            }
        }

        return html.Length;
    }

    private async Task<IPAddress?> PrivateAddressAsync(string host, CancellationToken ct)
    {
        var addresses = await (resolve ?? DefaultResolve)(host, ct).ConfigureAwait(false);
        return addresses.Length == 0 ? IPAddress.None : addresses.FirstOrDefault(a => !IsPublic(a));
    }

    private static Task<IPAddress[]> DefaultResolve(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);

    // The address is checked again when the connection is made, so a name that changes its answer between the check and the connect is refused too.
    private static SocketsHttpHandler Default(Func<string, CancellationToken, Task<IPAddress[]>> resolve) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            var addresses = await resolve(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
            var allowed = addresses.Where(IsPublic).ToArray();
            if (allowed.Length == 0 || allowed.Length != addresses.Length)
            {
                throw new HttpRequestException($"{context.DnsEndPoint.Host} resolves to a private address");
            }

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    private static LinkRead Failed(Uri url, string problem) => new(url, null, problem);
}
