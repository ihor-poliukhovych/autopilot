using System.CommandLine;
using System.Text;
using System.Text.RegularExpressions;
using Autopilot.AzureDevOps;
using Autopilot.Core.Analysis;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.Prompts;
using Autopilot.Core.Workspace;
using Autopilot.Diagnostics;

namespace Autopilot.Cli.Commands;

public static partial class DoctorCommand
{
    /// <summary>
    /// A warning (never a failure) for a server of the <c>mcp</c> setting that the project's <c>.mcp.json</c> does not have, or that
    /// does not start (ADR 0174). Runs go on without such a server. Null when the setting lists no server; OK when all start.
    /// <paramref name="probe"/> returns why a server did not start, or null.
    /// </summary>
    public static async Task<CheckResult?> McpServersCheckAsync(string projectRoot, AutopilotConfig config, CancellationToken ct,
        Func<Autopilot.Core.McpServerSpec, string, CancellationToken, Task<McpProbeResult?>>? probe = null,
        Func<string, string?>? getEnvironment = null, string? dataFolder = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        var listed = (config.Mcp ?? []).Select(m => m.Server).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList();
        if (listed.Count == 0)
        {
            return null;
        }

        // ADR 0280: the project's own .mcp.json first, then the repository's; the check names the file of each server.
        var lookup = Autopilot.Core.Mcp.ProjectMcpFiles.Find(projectRoot, dataFolder, listed);
        var found = lookup.Servers;
        var notes = new List<string>();
        foreach (var (name, source) in lookup.Sources.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (source.Kind == Autopilot.Core.Mcp.ProjectMcpFiles.ProjectKind)
            {
                notes.Add($"\"{name}\" comes from {source.File}" + (source.OverridesRepository ? ", and overrides the server of the same name in the repository's .mcp.json" : string.Empty));
            }
        }

        var problems = listed.Where(s => !found.ContainsKey(s))
            .Select(s => lookup.Problems is not null && lookup.Problems.TryGetValue(s, out var why) ? $"\"{s}\" is left out: {why}"
                : lookup.LocalFile is null ? $"\"{s}\" is not in .mcp.json" : $"\"{s}\" is neither in {lookup.LocalFile} nor in the repository's .mcp.json").ToList();
        var skipped = new List<string>();
        foreach (var (name, spec) in found)
        {
            var result = await (probe ?? ((s, dir, token) => ProbeMcpServerAsync(s, dir, config.PassEnvironment, token)))(spec, projectRoot, ct).ConfigureAwait(false);
            if (result is not null)
            {
                // ADR 0280: the command line of a server of the project's own file is never printed, so neither is a reason that quotes it.
                if (lookup.Sources.TryGetValue(name, out var from) && from.Kind == Autopilot.Core.Mcp.ProjectMcpFiles.ProjectKind)
                {
                    result = result with { Reason = result.Skip ? "its command was not found or cannot be started" : "it ends at once" };
                }

                if (result.Skip)
                {
                    skipped.Add($"\"{name}\" was not probed: {result.Reason}");
                }
                else
                {
                    problems.Add($"\"{name}\" does not start: {result.Reason}");
                }
            }

            // ADR 0245: the env block is expanded from this process; a variable that is not set gives the server an empty value.
            foreach (var variable in (spec.Env ?? new Dictionary<string, string>()).Values
                .SelectMany(v => Autopilot.Core.Mcp.McpEnvironment.Unset(v, getEnvironment)).Distinct(StringComparer.Ordinal))
            {
                problems.Add($"\"{name}\" has an env entry that refers to {variable}, which "
                    + (ChildEnvironment.IsNeverPassed(variable) ? "Autopilot never passes on" : "is not set and has no default"));
            }
        }

        if (problems.Count > 0)
        {
            return new CheckResult(CheckStatus.Warn, "MCP servers", string.Join("; ", problems.Concat(skipped).Concat(notes)) + ". Runs go on without them.",
                "Add the server to .mcp.json or take it out of the mcp setting, and make sure its command runs on this computer.");
        }

        return skipped.Count > 0
            ? new CheckResult(CheckStatus.Skip, "MCP servers", string.Join("; ", skipped.Concat(notes)))
            : new CheckResult(CheckStatus.Ok, "MCP servers", $"{listed.Count} listed, all start" + (notes.Count > 0 ? "; " + string.Join("; ", notes) : string.Empty));
    }

    /// <summary>What a probe found: a server that did not start (WARN) or one that cannot be probed the way a run starts it (SKIP).</summary>
    public sealed record McpProbeResult(string Reason, bool Skip);

    /// <summary>
    /// Finds the file a command name starts: a name with a folder is taken as it is; any other name is looked up in
    /// <paramref name="path"/>, on Windows with each of <paramref name="pathExt"/> added (so <c>npx</c> finds <c>npx.cmd</c>). Null when not found.
    /// </summary>
    public static string? ResolveMcpCommand(string command, string workingDirectory, string? path, string? pathExt, bool windows)
    {
        if (command.Contains('/', StringComparison.Ordinal) || command.Contains('\\', StringComparison.Ordinal))
        {
            return command;
        }

        var extensions = new List<string> { string.Empty };
        if (windows)
        {
            var listedExt = (string.IsNullOrWhiteSpace(pathExt) ? ".COM;.EXE;.BAT;.CMD" : pathExt)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            extensions = Path.HasExtension(command) ? [string.Empty, .. listedExt] : [.. listedExt, string.Empty];
        }

        var folders = new List<string>();
        if (windows)
        {
            folders.Add(workingDirectory);
        }

        folders.AddRange((path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var folder in folders)
        {
            foreach (var ext in extensions)
            {
                try
                {
                    var candidate = Path.Combine(folder, command + ext);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // An invalid PATH entry.
                }
            }
        }

        return null;
    }

    /// <summary>Starts a stdio server in the repository folder and waits two seconds: one that has ended by then did not start.
    /// It gets the allow-listed environment of an agent run, not the one of this process (ADR 0337).</summary>
    private static async Task<McpProbeResult?> ProbeMcpServerAsync(Autopilot.Core.McpServerSpec spec, string workingDirectory, IReadOnlyList<string> passEnvironment, CancellationToken ct)
    {
        var resolved = ResolveMcpCommand(spec.Command, workingDirectory, Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"), OperatingSystem.IsWindows());
        if (resolved is null)
        {
            return new McpProbeResult($"the command \"{spec.Command}\" was not found on PATH", Skip: true);
        }

        var info = new System.Diagnostics.ProcessStartInfo(resolved)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var arg in spec.Args)
        {
            info.ArgumentList.Add(arg);
        }

        ChildEnvironment.Apply(info.Environment, passEnvironment);
        foreach (var (variable, raw) in spec.Env ?? new Dictionary<string, string>())
        {
            info.Environment[variable] = Autopilot.Core.Mcp.McpEnvironment.Expand(raw, Environment.GetEnvironmentVariable);
        }

        System.Diagnostics.Process? process = null;
        try
        {
            process = Autopilot.Core.Process.ProcessStarter.Start(info);
            if (process is null)
            {
                return new McpProbeResult("the process could not be started", Skip: true);
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }

            return new McpProbeResult($"it ended at once with exit code {process.ExitCode}", Skip: false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new McpProbeResult(ex.Message, Skip: true);
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        // The kill is asynchronous: wait, so the repository folder is free when the probe returns.
                        process.WaitForExit(2000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already gone.
                }

                process.Dispose();
            }
        }
    }
}
