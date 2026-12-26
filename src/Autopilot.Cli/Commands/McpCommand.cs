using System.CommandLine;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Diagnostics;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>autopilot mcp diagnostics --project &lt;path&gt;</c>: the read-only diagnostics MCP server over stdio.
/// Claude Code starts it from the run's mcp.json. stdout carries only the protocol; every message for a
/// person goes to stderr.
/// </summary>
public static class McpCommand
{
    public static Command Create(ProjectOptions projectOption, CliContext context)
    {
        var diagnostics = new Command(
            "diagnostics",
            "Serve the project's diagnostics source (modules.diagnostics) as a read-only MCP server over stdio.");
        diagnostics.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var project = target.RepoRoot;
            JsonlDiagnosticsSource? source;
            try
            {
                var config = ConfigLoader.Load(project, target.DataFolder);
                source = DiagnosticsSourceFactory.Create(project, config.Modules.Diagnostics);
            }
            catch (Exception ex) when (ex is ConfigException or DiagnosticsConfigException)
            {
                await context.Error.WriteLineAsync($"The diagnostics server cannot start: {ex.Message}").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            if (source is null)
            {
                await context.Error.WriteLineAsync(
                    "Diagnostics is off (modules.diagnostics.type is \"none\"). Set it to \"jsonl\" with settings.path in .autopilot/autopilot.json.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            await DiagnosticsServer.RunStdioAsync(source, ct).ConfigureAwait(false);
            return ExitCodes.Ok;
        });

        var kb = new Command("kb", "Serve the project's knowledge base (kb_search and kb_read only) as a read-only MCP server over stdio, for the Ask box.");
        kb.SetAction(async (parse, ct) =>
        {
            var target = projectOption.Resolve(parse);
            var workspace = target.Workspace ?? projectOption.OpenWorkspace(parse);
            var index = Path.Combine(Path.GetTempPath(), "autopilot-kb-ask", $"index-{Guid.NewGuid():N}.db");
            try
            {
                await KbMcpServer.RunStdioAsync(AskConnector(target, workspace, index), ct).ConfigureAwait(false);
            }
            finally
            {
                foreach (var file in new[] { index, index + "-wal", index + "-shm", index + "-journal" })
                {
                    try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a temp file */ }
                }
            }

            return ExitCodes.Ok;
        });

        return new Command("mcp", "MCP servers that Claude Code starts during an agent run.") { diagnostics, kb };
    }

    /// <summary>The knowledge tools of the Ask box for one project, from the project's settings.</summary>
    internal static Autopilot.Core.Tools.KbToolConnector AskConnector(ProjectTarget target, Autopilot.Core.Workspace.Workspace workspace, string index)
    {
        string? storeRoot = null;
        string? knowledgeFolder = null;
        try
        {
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            storeRoot = KbStorage.RootFor(config, target.DataFolder);
            knowledgeFolder = config.Kb?.Folder;
        }
        catch (ConfigException) { /* no readable settings: the repository's entries only */ }

        return new Autopilot.Core.Tools.KbToolConnector(target.RepoRoot, null, index,
            new Autopilot.Core.Knowledge.KbProposalStore(workspace, target.Project?.Key ?? "ask"), "ask",
            Autopilot.Core.Tools.KbToolConnector.DefaultMaxReadChars, Autopilot.Core.Config.RepoAssets.None, storeRoot,
            knowledgeFolder: knowledgeFolder);
    }
}

public static class KbServerCommand
{
    /// <summary>The program and arguments Claude Code runs to start <c>autopilot mcp kb</c> for a workspace project.</summary>
    public static McpServerSpec Build(string? processPath, string? entryAssemblyPath, string projectKey, string workspaceRoot, Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrEmpty(processPath))
        {
            throw new InvalidOperationException("Cannot tell which program is running, so the knowledge base server command cannot be built.");
        }

        fileExists ??= File.Exists;
        string[] serverArgs = ["mcp", "kb", "--project", projectKey, "--workspace", workspaceRoot];
        if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(entryAssemblyPath))
        {
            var appHost = HookCommandLine.AppHostPath(entryAssemblyPath, OperatingSystem.IsWindows());
            return appHost is not null && fileExists(appHost)
                ? new McpServerSpec(appHost, serverArgs)
                : new McpServerSpec(processPath, [entryAssemblyPath, .. serverArgs]);
        }

        return new McpServerSpec(processPath, serverArgs);
    }
}

public static class DiagnosticsServerCommand
{
    /// <summary>
    /// The program and arguments Claude Code runs to start <c>autopilot mcp diagnostics</c> for the main
    /// project (not a worktree, so it reads the project's log and settings). Like the hook, the apphost
    /// (<c>autopilot.exe</c>) is preferred when the tool runs on the dotnet host.
    /// </summary>
    public static McpServerSpec Build(string? processPath, string? entryAssemblyPath, string projectRoot, Func<string, bool>? fileExists = null, string? dataFolder = null)
    {
        if (string.IsNullOrEmpty(processPath))
        {
            throw new InvalidOperationException("Cannot tell which program is running, so the diagnostics server command cannot be built.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        fileExists ??= File.Exists;
        // A workspace project is named by key and workspace (its folder is <workspace>/projects/<key>).
        string[] serverArgs = dataFolder is null
            ? ["mcp", "diagnostics", "--project", Path.GetFullPath(projectRoot)]
            : ["mcp", "diagnostics", "--project", Path.GetFileName(Path.GetFullPath(dataFolder)), "--workspace", Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(dataFolder)))!];
        var host = Path.GetFileNameWithoutExtension(processPath);
        if (string.Equals(host, "dotnet", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(entryAssemblyPath))
        {
            var appHost = HookCommandLine.AppHostPath(entryAssemblyPath, OperatingSystem.IsWindows());
            if (appHost is not null && fileExists(appHost))
            {
                return new McpServerSpec(appHost, serverArgs);
            }

            return new McpServerSpec(processPath, [entryAssemblyPath, .. serverArgs]);
        }

        return new McpServerSpec(processPath, serverArgs);
    }
}
