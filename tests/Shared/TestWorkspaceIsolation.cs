using System.Runtime.CompilerServices;

namespace Autopilot.Tests.Shared;

/// <summary>
/// Every test assembly gets a workspace folder of its own, so no test or dev build can open the live workspace
/// database in the user profile (#892, ADR 0100). An <c>AUTOPILOT_WORKSPACE</c> that is already set is kept.
/// The temp folder of the host comes first, in the same initializer, because the workspace folder is inside it.
/// </summary>
internal static class TestWorkspaceIsolation
{
#pragma warning disable CA2255 // A test assembly sets process state for all its tests before the first one runs.
    [ModuleInitializer]
    internal static void UseTemporaryWorkspace()
    {
        Autopilot.TestSupport.TestTempRoot.Use();
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AUTOPILOT_WORKSPACE")))
        {
            Environment.SetEnvironmentVariable(
                "AUTOPILOT_WORKSPACE",
                Path.Combine(Path.GetTempPath(), "autopilot-tests-workspace-" + Environment.ProcessId));
        }
    }
#pragma warning restore CA2255
}
