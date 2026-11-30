using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>What an upload answers: the stored name, the text a description uses for it and the page's address of the image.</summary>
public sealed record AttachmentView(string Name, string Reference, string Url);

/// <summary>
/// The images of task descriptions over HTTP. The upload is the image's bytes as the request body, so it is a change
/// like any other: <see cref="SessionGuard"/> wants the page's header and Origin (and the session when a key is
/// required). The type comes from the bytes, never from what the request says.
/// </summary>
internal static class AttachmentEndpoints
{
    public static async Task<IResult> UploadAsync(ProjectScope scope, HttpRequest request, TaskOperations tasks, CancellationToken ct)
    {
        var store = tasks.EditableAttachments(scope);
        if (request.ContentLength > TaskAttachments.MaxBytes || await ReadAsync(request.Body, ct).ConfigureAwait(false) is not { } content)
        {
            return Results.Json(new { error = TaskAttachments.TooLargeMessage }, statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var name = store.Save(content);
        var url = $"/api/projects/{Uri.EscapeDataString(scope.Project.Key)}/attachments/{name}";
        return Results.Created(url, new AttachmentView(name, TaskAttachments.Scheme + name, url));
    }

    /// <summary>One stored image. Only a name the store can have made is looked up, so no path can be asked for.</summary>
    public static IResult Serve(ProjectScope scope, string name, HttpContext context)
    {
        var path = TaskAttachments.For(scope.Workspace, scope.Project.Key).Find(name)
            ?? throw new NotFoundException("There is no such image.");
        var headers = context.Response.Headers;
        // Opened on its own, the image may not run or load anything.
        headers["Content-Security-Policy"] = "default-src 'none'; sandbox; frame-ancestors 'none'";
        // A name is a hash of the content, so the browser may keep its copy; "private" keeps shared caches out.
        headers.CacheControl = "private, max-age=31536000, immutable";
        return Results.File(path, TaskAttachments.ContentType(name));
    }

    /// <summary>The body, or null when it is longer than an image may be (the length header can be missing or wrong).</summary>
    private static async Task<byte[]?> ReadAsync(Stream body, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > TaskAttachments.MaxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
