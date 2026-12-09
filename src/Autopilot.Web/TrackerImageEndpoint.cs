using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>
/// The images of a tracker task's description. They need the tracker's sign-in, so the page asks here and the server reads
/// them with the same credential it reads the tracker with: no token reaches the browser. The source only takes addresses of
/// the tracker's own attachment endpoint and only returns PNG, JPEG, GIF or WebP.
/// </summary>
internal static class TrackerImageEndpoint
{
    public static async Task<IResult> ServeAsync(ProjectScope scope, string? url, HttpContext context, CancellationToken ct)
    {
        if (scope.Project.TaskSource == ProjectRegistry.LocalSource || string.IsNullOrWhiteSpace(url))
        {
            throw new NotFoundException("There is no such image.");
        }

        var config = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder);
        var source = scope.Options.Sources.Create(scope.Project.RepositoryFolder, config, scope.DataFolder, scope.LocalTasks);
        TrackerImage? image;
        try
        {
            image = source is ITrackerImages images ? await images.ReadImageAsync(url, ct).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A sign-in that is gone or no network: the page shows its alt text. The reason stays out of the answer.
            image = null;
        }

        if (image is null)
        {
            throw new NotFoundException("There is no such image.");
        }

        var headers = context.Response.Headers;
        headers["Content-Security-Policy"] = "default-src 'none'; sandbox; frame-ancestors 'none'";
        headers["X-Content-Type-Options"] = "nosniff";
        headers.CacheControl = "private, max-age=3600";
        return Results.Bytes(image.Content, image.ContentType);
    }
}
