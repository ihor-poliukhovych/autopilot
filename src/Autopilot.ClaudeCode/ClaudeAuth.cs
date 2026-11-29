using System.Diagnostics;
using System.Text.Json;
using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode;

/// <summary>The Claude Code sign-in of this computer, as <c>claude auth status</c> reports it. Never holds a token.</summary>
public sealed record ClaudeAuthStatus(bool LoggedIn, string? Email, string? Subscription, string? Plan, string? Problem);

/// <summary>
/// Reads and renews the Claude Code sign-in that every agent run uses. The sign-in belongs to the computer,
/// not to a project: it lives in the Claude Code config folder of the user.
/// </summary>
public static class ClaudeAuth
{
    /// <summary>The command a person runs to sign in again.</summary>
    public const string LoginCommand = "claude auth login";

    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Reads the JSON that <c>claude auth status</c> prints. Only the account fields are kept.</summary>
    public static ClaudeAuthStatus Parse(string standardOutput, int exitCode)
    {
        var text = standardOutput.Trim();
        var start = text.IndexOf('{');
        if (start >= 0)
        {
            try
            {
                using var document = JsonDocument.Parse(text[start..]);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("loggedIn", out var loggedIn)
                    && loggedIn.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return new ClaudeAuthStatus(
                        loggedIn.GetBoolean(),
                        Text(root, "email"),
                        Text(root, "subscriptionType"),
                        Text(root, "planTier"),
                        loggedIn.GetBoolean() ? null : "Claude Code is not signed in on this computer.");
                }
            }
            catch (JsonException)
            {
                // Not the JSON we know: reported below as a problem with the first line.
            }
        }

        var firstLine = text.Split('\n', 2)[0].Trim();
        return new ClaudeAuthStatus(false, null, null, null,
            firstLine.Length > 0 ? firstLine : $"\"claude auth status\" ended with exit code {exitCode} and printed nothing.");
    }

    /// <summary>Runs <c>claude auth status</c> with the same program the agent runs use.</summary>
    public static async Task<ClaudeAuthStatus> StatusAsync(string configuredExecutable, CancellationToken ct)
    {
        if (ClaudeExecutableResolver.Resolve(configuredExecutable) is not { } executable)
        {
            return NotFound(configuredExecutable);
        }

        var result = await ProcessRunner.RunAsync(executable, ["auth", "status"], Environment.CurrentDirectory, StatusTimeout, ct: ct).ConfigureAwait(false);
        return result.TimedOut
            ? new ClaudeAuthStatus(false, null, null, null, "\"claude auth status\" did not answer in 30 seconds.")
            : Parse(result.StandardOutput, result.ExitCode);
    }

    /// <summary>
    /// Opens <c>claude auth login</c> in a console window of its own; the person signs in there and in the browser it
    /// opens. Returns null when the window was opened, otherwise the reason it could not be.
    /// </summary>
    public static string? StartLogin(string configuredExecutable)
    {
        if (!OperatingSystem.IsWindows())
        {
            return $"A console window can only be opened on Windows. Run \"{LoginCommand}\" in a terminal.";
        }

        if (ClaudeExecutableResolver.Resolve(configuredExecutable) is not { } executable)
        {
            return NotFound(configuredExecutable).Problem;
        }

        try
        {
            // Shell execute gives the console program a window of its own, so its prompts are visible.
            using var process = Process.Start(new ProcessStartInfo(executable, "auth login") { UseShellExecute = true });
            return process is null ? "The sign-in window could not be opened." : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"The sign-in window could not be opened: {ex.Message}";
        }
    }

    private static ClaudeAuthStatus NotFound(string configured) =>
        new(false, null, null, null, $"Claude Code was not found (\"{configured}\"). Install it or put claude on PATH.");

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
