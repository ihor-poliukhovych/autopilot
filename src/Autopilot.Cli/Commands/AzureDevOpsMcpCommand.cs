using System.CommandLine;
using Autopilot.AzureDevOps;
using Autopilot.AzureDevOps.Mcp;

namespace Autopilot.Cli.Commands;

/// <summary>
/// <c>autopilot ado mcp</c>: the read-only Azure DevOps MCP server over stdio, for Claude Code sessions and
/// agents. It uses the project's Azure DevOps settings and the user's <c>az login</c>. stdout carries only
/// the protocol; every message for a person goes to stderr.
/// </summary>
public static class AzureDevOpsMcpCommand
{
    public static Command Create(ProjectOptions options, CliContext context)
    {
        var mcp = new Command(
            "mcp",
            "Serve the project's Azure DevOps work items, pull requests and branches as a read-only MCP server over stdio (uses az login).");
        mcp.SetAction((parse, ct) =>
        {
            // Always the user's az login, whatever "auth" the project uses for the pool; tests may pass their own tokens.
            var moduleOptions = context.AzureDevOps ?? new AzureDevOpsModuleOptions();
            // The project's azureConfigDir (if any) is applied by the module when it builds the provider.
            if (moduleOptions.Tokens is null)
            {
                moduleOptions = moduleOptions with { UseAzureCli = true };
            }

            // Nothing but the protocol may reach stdout, so the module never gets the real output writer.
            var moduleContext = context with { Out = TextWriter.Null, AzureDevOps = moduleOptions };

            return AzureDevOpsCommand.RunAsync(options, moduleContext, parse, requireRepository: false, async (module, _) =>
            {
                IAzureDevOpsClient client = context.AzureDevOpsClient ?? module.Client;
                await AzureDevOpsMcpServer.RunStdioAsync(client, module.Settings.Repository, ct).ConfigureAwait(false);
                return ExitCodes.Ok;
            }, ct);
        });

        return mcp;
    }
}
