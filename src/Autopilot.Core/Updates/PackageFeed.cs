using System.Text.Json;

namespace Autopilot.Core.Updates;

/// <summary>Where releases are looked up. The default is the public NuGet.org feed; tests point it at a fake.</summary>
public sealed record PackageFeedOptions
{
    /// <summary>The feed that <c>dotnet tool update</c> reads (the v3 service index of NuGet.org).</summary>
    public const string SourceUrl = "https://api.nuget.org/v3/index.json";

    /// <summary>The list of published versions of the package.</summary>
    public string VersionsUrl { get; init; } = "https://api.nuget.org/v3-flatcontainer/autopilot/index.json";

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Asks the package feed which versions of Autopilot exist. One GET with no body, no cookies and no sign-in. Any failure is
/// null, never an exception.
/// </summary>
public sealed class PackageFeed(HttpClient http, PackageFeedOptions? options = null)
{
    private readonly PackageFeedOptions _options = options ?? new PackageFeedOptions();

    /// <summary>The newest stable version (no pre-release part), or null when none exists or the feed cannot be reached.</summary>
    public async Task<string?> LatestAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, _options.VersionsUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", "autopilot-update-check");
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (!json.RootElement.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return versions.EnumerateArray()
                .Select(v => v.GetString())
                .OfType<string>()
                .Where(v => !v.Contains('-', StringComparison.Ordinal) && Version.TryParse(v, out _))
                .OrderByDescending(v => Version.Parse(v))
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            return null;
        }
    }

    /// <summary>True when <paramref name="release"/> is newer than the running version (a pre-release of the same number is older).</summary>
    public static bool IsNewer(string release, AppVersion current)
    {
        if (!Version.TryParse(release, out var latest))
        {
            return false;
        }

        if (!Version.TryParse(current.BaseNumber, out var installed))
        {
            return true;
        }

        var order = latest.CompareTo(installed);
        return order > 0 || (order == 0 && current.Number.Contains('-', StringComparison.Ordinal));
    }
}
