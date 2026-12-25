using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

/// <summary>The sources of a checkout that the class filter of gate.scope "ci" reads (ADR 0236, 0267).</summary>
public sealed partial class GateFactsCollector
{
    /// <summary>The C# sources under the folder of a test project (bin and obj left out); empty when they cannot be read (ADR 0236).</summary>
    private static IReadOnlyList<TestSource> TestSourcesOf(string root, string project)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, project)))!;
            var result = new List<TestSource>();
            foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                if (relative.Split('/').Any(p => p is "bin" or "obj"))
                {
                    continue;
                }

                result.Add(new TestSource(relative, File.ReadAllText(file)));
            }

            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The scripts and styles under the folder of a project (bin, obj and node_modules left out); null when they cannot be read (ADR 0267).</summary>
    private static IReadOnlyList<TestSource>? ScriptSourcesOf(string root, string project)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, project)))!;
            return [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".js" or ".mjs" or ".css")
                .Select(f => (File: f, Relative: Path.GetRelativePath(root, f).Replace('\\', '/')))
                .Where(f => !f.Relative.Split('/').Any(p => p is "bin" or "obj" or "node_modules"))
                .Select(f => new TestSource(f.Relative, File.ReadAllText(f.File)))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
