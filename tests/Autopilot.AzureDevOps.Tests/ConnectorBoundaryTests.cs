using System.Text.RegularExpressions;

namespace Autopilot.AzureDevOps.Tests;

/// <summary>
/// Keeps every Azure DevOps call behind the typed connector: no REST URLs and no <c>az</c> process outside it.
/// Only AzureCliLauncher.cs and AzureDevOpsCredential.cs (the AzureCliTokenProvider) may start <c>az</c>.
/// RemoteUrl.cs and ConventionDetector.cs may mention dev.azure.com because they only parse git remotes.
/// </summary>
public sealed class ConnectorBoundaryTests
{
    private const string ConnectorFolder = "Autopilot.AzureDevOps";

    private static readonly string[] AzStarters = ["AzureCliLauncher.cs", "AzureDevOpsCredential.cs"];

    // new ProcessStartInfo("az"...), Process.Start("az"...), RunAsync("az", ...), "az.cmd" / "az.exe" as the file name argument.
    private static readonly Regex AzStart = new(
        @"(ProcessStartInfo|Process\.Start|Run\w*|Launch\w*)\s*\(\s*(@|\$)?""az(\.cmd|\.exe)?""",
        RegexOptions.Compiled);

    private static string SrcFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", ConnectorFolder)))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src");
    }

    private static IEnumerable<(string Folder, string Name, string Text)> SourceFiles()
    {
        var src = SrcFolder();
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (relative.Split('/').Any(p => p is "bin" or "obj")) continue;
            yield return (relative.Split('/')[0], Path.GetFileName(file), File.ReadAllText(file));
        }
    }

    [Fact]
    public void No_file_outside_the_connector_builds_apis_urls()
    {
        var offenders = SourceFiles().Where(f => f.Folder != ConnectorFolder && f.Text.Contains("_apis/")).Select(f => f.Folder + "/" + f.Name).ToList();

        Assert.True(offenders.Count == 0, "Move these onto AzureDevOpsClient: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Inside_the_connector_only_AzureDevOpsClient_files_build_apis_urls()
    {
        var offenders = SourceFiles()
            .Where(f => f.Folder == ConnectorFolder && !f.Name.StartsWith("AzureDevOpsClient", StringComparison.Ordinal) && f.Name.EndsWith(".cs", StringComparison.Ordinal) && f.Text.Contains("_apis/"))
            .Select(f => f.Name).ToList();

        Assert.True(offenders.Count == 0, "Only AzureDevOpsClient*.cs may build _apis/ URLs: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Only_AzureCliLauncher_and_AzureDevOpsCredential_start_az()
    {
        var offenders = SourceFiles()
            .Where(f => !(f.Folder == ConnectorFolder && AzStarters.Contains(f.Name)) && AzStart.IsMatch(f.Text))
            .Select(f => f.Folder + "/" + f.Name).ToList();

        Assert.True(offenders.Count == 0, "Only AzureCliLauncher.cs and AzureDevOpsCredential.cs may start az: " + string.Join(", ", offenders));
    }

    [Fact]
    public void Only_remote_parsers_and_the_connector_settings_mention_dev_azure_com_in_code()
    {
        string[] allowed = ["RemoteUrl.cs", "ConventionDetector.cs", "AzureDevOpsSettings.cs"];
        var offenders = SourceFiles()
            .Where(f => f.Text.Contains("dev.azure.com", StringComparison.OrdinalIgnoreCase) && !allowed.Contains(f.Name))
            .Select(f => f.Folder + "/" + f.Name).ToList();

        Assert.True(offenders.Count == 0, "Unexpected dev.azure.com in: " + string.Join(", ", offenders));
    }
}
