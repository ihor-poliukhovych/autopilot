using System.Net;

namespace Autopilot.Core.Net;

/// <summary>
/// Keeps a secret on its own host: compares the host of a target address with the allowed hosts before a request is
/// built, and refuses a redirect response instead of following it. Callers that hold a secret use it on every send.
/// </summary>
public static class OutboundHostGuard
{
    /// <summary>Throws when <paramref name="target"/> is not an absolute https address on one of <paramref name="allowedHosts"/>.</summary>
    public static void EnsureAllowed(Uri target, string secretName, params string?[] allowedHosts)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsAbsoluteUri || !IsAllowed(target, allowedHosts))
            throw new InvalidOperationException(
                $"Refused: the {secretName} may not be sent to host '{(target.IsAbsoluteUri ? target.Host : "(relative address)")}'. Nothing was sent.");
    }

    public static bool IsAllowed(Uri target, params string?[] allowedHosts)
    {
        if (!target.IsAbsoluteUri) return false;
        // https only, except a loopback host (local fakes and tests).
        if (target.Scheme != Uri.UriSchemeHttps && !(target.Scheme == Uri.UriSchemeHttp && target.IsLoopback)) return false;
        return allowedHosts.Any(h => !string.IsNullOrWhiteSpace(h)
            && string.Equals(h, target.Host, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A redirect is never followed. Throws for any 3xx response, naming the host it points to (the address itself is
    /// not printed: it may carry a query).
    /// </summary>
    public static void EnsureNotRedirected(HttpResponseMessage response, string secretName)
    {
        var code = (int)response.StatusCode;
        if (code is < 300 or > 399) return;
        var location = response.Headers.Location;
        var host = location is { IsAbsoluteUri: true } ? location.Host : "(same host)";
        throw new InvalidOperationException(
            $"Refused: the {secretName} request was answered with a redirect ({code}) to '{host}'. Redirects are not followed.");
    }

    /// <summary>
    /// For a handler that follows redirects itself: build it with this so each hop is a refused response.
    /// </summary>
    public static HttpClientHandler NoRedirectHandler() => new() { AllowAutoRedirect = false };
}
