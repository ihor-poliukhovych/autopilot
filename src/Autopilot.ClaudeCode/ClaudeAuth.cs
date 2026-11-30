using System.Diagnostics;
using System.Text.Json;
using Autopilot.Core.Process;

namespace Autopilot.ClaudeCode;

/// <summary>The Claude Code sign-in of this computer, as <c>claude auth status</c> and a real call report it. Never holds a token.</summary>
public sealed record ClaudeAuthStatus(bool LoggedIn, string? Email, string? Subscription, string? Plan, string? Problem);

/// <summary>
/// Reads and renews the Claude Code sign-in that every agent run uses. The sign-in belongs to the computer,
/// not to a project: it lives in the Claude Code config folder of the user.
/// </summary>
public static class ClaudeAuth
{
    /// <summary>The command a person runs to sign in again.</summary>
    public const string LoginCommand = "claude auth login";

    /// <summary>The prompt of the minimal real call that proves the agent can run.</summary>
    public const string ProbePrompt = "Reply with the single word OK.";

    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Runs one <c>claude</c> command. Tests give a fake one; the real one is <see cref="RunClaudeAsync"/>.</summary>
    public delegate Task<ProcessResult> ClaudeCommand(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct);

    /// <summary>How the sign-in is started, by platform.</summary>
    public enum LoginPlatform { Windows, MacOs, Linux }

    /// <summary>What a sign-in start did. <paramref name="Url"/> is the sign-in page when the job printed one.</summary>
    public sealed record LoginResult(bool Started, string? Problem, string? Url, string? Hint);

    /// <summary>The platform-specific starts. Tests give a fake one.</summary>
    public interface ILoginLauncher
    {
        /// <summary>A console window of its own (Windows). Returns the problem, or null.</summary>
        string? OpenConsoleWindow(string executable);

        /// <summary>Terminal.app running the command (macOS). Returns the problem, or null.</summary>
        string? OpenMacTerminal(string executable);

        /// <summary>A background job; waits a little for the sign-in address it prints.</summary>
        LoginResult StartBackgroundJob(string executable);
    }

    public static LoginPlatform CurrentPlatform =>
        OperatingSystem.IsWindows() ? LoginPlatform.Windows : OperatingSystem.IsMacOS() ? LoginPlatform.MacOs : LoginPlatform.Linux;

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

    /// <summary>
    /// Starts <c>claude</c> the way an agent run does: the same program, the allow-listed environment of
    /// <see cref="ClaudeEnvironment"/> (no ANTHROPIC_* variables, so the subscription login is used) and the folder of
    /// this process as working folder.
    /// </summary>
    public static Task<ProcessResult> RunClaudeAsync(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(executable) { WorkingDirectory = Environment.CurrentDirectory };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return ProcessRunner.RunAsync(startInfo, timeout, ct: ct, cleanEnvironment: true);
    }

    /// <summary>
    /// "Signed in" means the agent can run: <c>claude auth status</c> says so and then a minimal real call
    /// (<c>claude -p</c>) succeeds, both in the environment the agent runs get. A stored profile alone never counts.
    /// </summary>
    public static async Task<ClaudeAuthStatus> StatusAsync(string configuredExecutable, CancellationToken ct, ClaudeCommand? command = null)
    {
        command ??= RunClaudeAsync;
        if (ClaudeExecutableResolver.Resolve(configuredExecutable) is not { } executable)
        {
            return NotFound(configuredExecutable);
        }

        var result = await command(executable, ["auth", "status"], StatusTimeout, ct).ConfigureAwait(false);
        var status = result.TimedOut
            ? new ClaudeAuthStatus(false, null, null, null, "\"claude auth status\" did not answer in 30 seconds.")
            : Parse(result.StandardOutput, result.ExitCode);
        if (!status.LoggedIn)
        {
            return status;
        }

        var probe = await command(executable, ["-p", ProbePrompt, "--output-format", "json"], ProbeTimeout, ct).ConfigureAwait(false);
        return ProbeProblem(probe) is { } problem
            ? status with { LoggedIn = false, Problem = $"The profile says signed in, but a real call failed: {problem}" }
            : status;
    }

    /// <summary>The error of the minimal real call, or null when it worked.</summary>
    public static string? ProbeProblem(ProcessResult probe)
    {
        if (probe.TimedOut)
        {
            return "Claude Code did not answer in 90 seconds.";
        }

        var text = probe.StandardOutput.Trim();
        var start = text.IndexOf('{');
        if (start >= 0)
        {
            try
            {
                using var document = JsonDocument.Parse(text[start..]);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("is_error", out var flag) && flag.ValueKind == JsonValueKind.True)
                    {
                        return Text(root, "result") is { Length: > 0 } message ? message : "Claude Code reported an error.";
                    }

                    if (probe.ExitCode == 0)
                    {
                        return null;
                    }
                }
            }
            catch (JsonException)
            {
                // Not JSON: judged by the text and the exit code below.
            }
        }

        var all = text.Length > 0 ? text : probe.StandardError.Trim();
        if (probe.ExitCode == 0 && !LooksSignedOut(all))
        {
            return null;
        }

        var firstLine = all.Split('\n', 2)[0].Trim();
        return firstLine.Length > 0 ? firstLine : $"\"claude -p\" ended with exit code {probe.ExitCode} and printed nothing.";
    }

    /// <summary>
    /// Starts <c>claude auth login</c> as the platform allows: a console window on Windows, Terminal on macOS, a
    /// background job that prints the sign-in address on Linux. When none can start, the problem says so and the caller
    /// shows <see cref="LoginCommand"/> to run by hand and to press Check again.
    /// </summary>
    public static LoginResult StartLogin(string configuredExecutable, LoginPlatform? platform = null, ILoginLauncher? launcher = null)
    {
        launcher ??= new SystemLoginLauncher();
        if (ClaudeExecutableResolver.Resolve(configuredExecutable) is not { } executable)
        {
            return new LoginResult(false, NotFound(configuredExecutable).Problem, null, null);
        }

        switch (platform ?? CurrentPlatform)
        {
            case LoginPlatform.Windows:
            {
                var problem = launcher.OpenConsoleWindow(executable);
                return problem is null
                    ? new LoginResult(true, null, null, "A console window opened. Sign in there and in the browser it opens, then press Check again.")
                    : new LoginResult(false, problem, null, null);
            }

            case LoginPlatform.MacOs:
            {
                var problem = launcher.OpenMacTerminal(executable);
                if (problem is null)
                {
                    return new LoginResult(true, null, null, "Terminal opened. Sign in there and in the browser it opens, then press Check again.");
                }

                // Terminal could not be driven (no permission to automate it): the background job still shows the address.
                var job = launcher.StartBackgroundJob(executable);
                return job.Started ? job : new LoginResult(false, problem, null, null);
            }

            default:
                return launcher.StartBackgroundJob(executable);
        }
    }

    /// <summary>The first https address in a line of the sign-in job's output.</summary>
    public static string? FindUrl(string? line)
    {
        if (string.IsNullOrEmpty(line))
        {
            return null;
        }

        var at = line.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var end = line.IndexOfAny([' ', '\t', '\r', '\n', '"', '\''], at);
        return end < 0 ? line[at..] : line[at..end];
    }

    private static bool LooksSignedOut(string text) =>
        text.Contains("not logged in", StringComparison.OrdinalIgnoreCase) || text.Contains("/login", StringComparison.OrdinalIgnoreCase);

    private static ClaudeAuthStatus NotFound(string configured) =>
        new(false, null, null, null, $"Claude Code was not found (\"{configured}\"). Install it or put claude on PATH.");

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed class SystemLoginLauncher : ILoginLauncher
    {
        public string? OpenConsoleWindow(string executable)
        {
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

        public string? OpenMacTerminal(string executable)
        {
            try
            {
                var shell = "'" + executable.Replace("'", "'\\''") + "' auth login";
                var script = "tell application \"Terminal\" to do script \"" + shell.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                var start = new ProcessStartInfo("osascript") { UseShellExecute = false, RedirectStandardError = true };
                start.ArgumentList.Add("-e");
                start.ArgumentList.Add(script);
                start.ArgumentList.Add("-e");
                start.ArgumentList.Add("tell application \"Terminal\" to activate");
                using var process = Process.Start(start);
                if (process is null)
                {
                    return "Terminal could not be opened.";
                }

                if (!process.WaitForExit(10_000))
                {
                    return "Terminal did not answer.";
                }

                return process.ExitCode == 0 ? null : $"Terminal could not be opened: {process.StandardError.ReadToEnd().Trim()}";
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return $"Terminal could not be opened: {ex.Message}";
            }
        }

        public LoginResult StartBackgroundJob(string executable)
        {
            try
            {
                var start = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Environment.CurrentDirectory,
                };
                start.ArgumentList.Add("auth");
                start.ArgumentList.Add("login");
                var process = new Process { StartInfo = start };
                var found = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnLine(object? sender, DataReceivedEventArgs e)
                {
                    if (FindUrl(e.Data) is { } url)
                    {
                        found.TrySetResult(url);
                    }
                }

                process.OutputDataReceived += OnLine;
                process.ErrorDataReceived += OnLine;
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // The job waits for the browser sign-in; it is stopped after five minutes.
                _ = Task.Delay(TimeSpan.FromMinutes(5)).ContinueWith(_ =>
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(true);
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Already gone.
                    }
                });

                return found.Task.Wait(TimeSpan.FromSeconds(15))
                    ? new LoginResult(true, null, found.Task.Result, "Open the sign-in page, sign in, then press Check again.")
                    : new LoginResult(true, null, null, "The sign-in started in the background; the browser should open on this computer. Then press Check again.");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return new LoginResult(false, $"The sign-in could not be started: {ex.Message}", null, null);
            }
        }
    }
}
