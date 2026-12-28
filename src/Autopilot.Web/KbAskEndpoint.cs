using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>Request body of POST /kb/ask.</summary>
public sealed record KbAskBody(string? Question);

/// <summary>
/// POST /api/projects/{key}/kb/ask: one read-only agent run answers one question from the knowledge base (task 728). The answer
/// exists only in this response. Nothing is stored: no proposal, no file in the repository or the workspace, no history. The run's
/// own files go to a folder in the system temp folder that is deleted afterwards.
/// </summary>
public static class KbAskEndpoint
{
    public static async Task<IResult> HandleAsync(string key, KbAskBody? body, ProjectScopes scopes, WebUiOptions options, CancellationToken ct)
    {
        var question = KbAsk.Validate(body?.Question);
        var scope = scopes.Get(key);
        if (options.KbAsk?.Invoke(scope.Project) is not { } ask)
        {
            return Failure(503, "Asking the knowledge base is not available in this build of Autopilot.");
        }

        var runFolder = Path.Combine(Path.GetTempPath(), "autopilot-kb-ask", Guid.NewGuid().ToString("N"));
        try
        {
            // RequestAborted cancels the run: the browser's Cancel, or leaving the page.
            var places = new KbAskPlaces(HomeEnabled(scope), KnowledgeHomePages.Folder(scope), KnowledgeFolderPages.Configured(scope));
            var answer = await ask.AskAsync(question, scope.Project.RepositoryFolder, runFolder, ct, places).ConfigureAwait(false);
            return Results.Ok(new { state = answer.State, answer = answer.Answer, sources = answer.Sources.Select(s => new { path = s.Path, title = s.Title, kind = s.Kind }), seconds = answer.Seconds });
        }
        catch (KbAskFailedException ex)
        {
            return Failure(502, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(runFolder)) Directory.Delete(runFolder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a temp folder; the system clears it */ }
        }
    }

    private static bool HomeEnabled(ProjectScope scope)
    {
        try { return HomeKnowledge.Resolve(scope.Settings.Read().Config); }
        catch (Autopilot.Core.Config.ConfigException) { return true; }
    }

    private static IResult Failure(int status, string message) => Results.Json(new { error = message, problems = new[] { message } }, statusCode: status);
}
