using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Process;

namespace Autopilot.Core.Knowledge;

/// <summary>
/// The knowledge base pull request on GitHub, through the <c>gh</c> command line: the open pull request of the branch
/// gets the new title and description, or a draft one is opened. It never marks it ready and never merges it.
/// </summary>
public sealed class GhKbPullRequests(string repositoryFolder, Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run = null, bool draft = true) : IKbPullRequests
{
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> _run =
        run ?? ((args, ct) => ProcessRunner.RunAsync("gh", args, repositoryFolder, TimeSpan.FromMinutes(2), null, ct));

    public async Task<KbPullRequest> EnsureDraftAsync(KbPullRequestRequest request, CancellationToken ct)
    {
        var list = await _run(["pr", "list", "--head", request.Branch, "--base", request.BaseBranch, "--state", "open", "--json", "number,url"], ct).ConfigureAwait(false);
        if (!list.Succeeded)
        {
            throw new InvalidOperationException($"gh pr list failed: {list.StandardError.Trim()}");
        }

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(list.StandardOutput) ? "[]" : list.StandardOutput);
        var open = doc.RootElement.EnumerateArray().FirstOrDefault();
        if (open.ValueKind == JsonValueKind.Object)
        {
            var number = open.GetProperty("number").GetInt32();
            var url = open.GetProperty("url").GetString() ?? string.Empty;
            var edit = await _run(["pr", "edit", number.ToString(CultureInfo.InvariantCulture), "--title", request.Title, "--body", request.Body], ct).ConfigureAwait(false);
            if (!edit.Succeeded)
            {
                throw new InvalidOperationException($"gh pr edit failed: {edit.StandardError.Trim()}");
            }

            return new KbPullRequest(number, url, false);
        }

        string[] draftFlag = draft ? ["--draft"] : [];
        var create = await _run(["pr", "create", .. draftFlag, "--base", request.BaseBranch, "--head", request.Branch, "--title", request.Title, "--body", request.Body], ct).ConfigureAwait(false);
        if (!create.Succeeded)
        {
            throw new InvalidOperationException($"gh pr create failed: {create.StandardError.Trim()}");
        }

        var created = create.StandardOutput.Trim().Split('\n').LastOrDefault(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase))?.Trim() ?? create.StandardOutput.Trim();
        return int.TryParse(created.TrimEnd('/').Split('/').Last(), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? new KbPullRequest(n, created, true)
            : throw new InvalidOperationException($"gh pr create gave no pull request address: {created}");
    }

    public async Task<bool> IsOpenAsync(int number, CancellationToken ct)
    {
        var view = await _run(["pr", "view", number.ToString(CultureInfo.InvariantCulture), "--json", "state"], ct).ConfigureAwait(false);
        if (!view.Succeeded)
        {
            throw new InvalidOperationException($"gh pr view failed: {view.StandardError.Trim()}");
        }

        using var doc = JsonDocument.Parse(view.StandardOutput);
        return string.Equals(doc.RootElement.GetProperty("state").GetString(), "OPEN", StringComparison.OrdinalIgnoreCase);
    }
}
