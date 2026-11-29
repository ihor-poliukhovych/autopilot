using Microsoft.Extensions.FileSystemGlobbing;

namespace Autopilot.Core.Analysis;

/// <summary>Suggests risk paths (changes that always need a person) and rule documents for the agent's context.</summary>
public static class PathSuggester
{
    /// <summary>The prompt budget for context documents, the same as the prompt builder's.</summary>
    public const long ContextBudgetBytes = 40 * 1024;

    /// <param name="Stack">"dotnet" for a rule that only means something in a .NET repository; null for every repository.</param>
    private sealed record RiskRule(string Pattern, string Reason, Func<IndexEntry, bool> Exists, string? Stack = null);

    private static Func<IndexEntry, bool> File(params string[] names) => e => !e.IsDirectory && names.Any(e.NameIs);

    private static Func<IndexEntry, bool> Ext(params string[] extensions) => e => !e.IsDirectory && extensions.Any(e.HasExtension);

    private static Func<IndexEntry, bool> Folder(params string[] names) => e => e.IsDirectory && names.Any(e.NameIs);

    private static Func<IndexEntry, bool> TopFolder(string name) => e => e.IsDirectory && e.Path.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static Func<IndexEntry, bool> NameLike(string prefix, string extension) =>
        e => !e.IsDirectory && e.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && e.HasExtension(extension);

    private static readonly RiskRule[] Rules =
    [
        // Project, dependency and lock files.
        new("**/*.csproj", "project files (.csproj found)", Ext(".csproj"), "dotnet"),
        new("**/*.fsproj", "project files (.fsproj found)", Ext(".fsproj"), "dotnet"),
        new("**/*.sln", "solution files", Ext(".sln"), "dotnet"),
        new("**/*.slnx", "solution files", Ext(".slnx"), "dotnet"),
        new("**/Directory.Build.*", "shared build settings (Directory.Build.* found)", e => !e.IsDirectory && e.Name.StartsWith("Directory.Build.", StringComparison.OrdinalIgnoreCase), "dotnet"),
        new("**/Directory.Packages.props", "central package versions", File("Directory.Packages.props"), "dotnet"),
        new("**/*.props", "MSBuild props files", Ext(".props"), "dotnet"),
        new("**/*.targets", "MSBuild targets files", Ext(".targets"), "dotnet"),
        new("global.json", "SDK version pin", File("global.json"), "dotnet"),
        new("**/nuget.config", "package sources", File("nuget.config"), "dotnet"),
        new("**/packages.lock.json", "NuGet lock file", File("packages.lock.json"), "dotnet"),
        new("**/package.json", "Node manifest (dependencies and scripts)", File("package.json")),
        new("**/package-lock.json", "npm lock file", File("package-lock.json")),
        new("**/pnpm-lock.yaml", "pnpm lock file", File("pnpm-lock.yaml")),
        new("**/yarn.lock", "yarn lock file", File("yarn.lock")),
        new("**/pyproject.toml", "Python project file", File("pyproject.toml")),
        new("**/setup.py", "Python project file", File("setup.py")),
        new("**/requirements*.txt", "Python dependency list", NameLike("requirements", ".txt")),
        new("**/poetry.lock", "Poetry lock file", File("poetry.lock")),
        new("**/uv.lock", "uv lock file", File("uv.lock")),
        new("**/Pipfile*", "Pipenv files", File("Pipfile", "Pipfile.lock")),
        new("**/go.mod", "Go module file", File("go.mod")),
        new("**/go.sum", "Go checksums", File("go.sum")),
        new("**/Cargo.toml", "Rust manifest", File("Cargo.toml")),
        new("**/Cargo.lock", "Rust lock file", File("Cargo.lock")),
        new("**/pom.xml", "Maven project file", File("pom.xml")),
        new("**/build.gradle*", "Gradle build files", e => !e.IsDirectory && e.Name.StartsWith("build.gradle", StringComparison.OrdinalIgnoreCase)),

        // Node package manager, workspace tool, compiler, lint and formatter settings, git hooks.
        new("**/.npmrc", "package manager settings and registries", File(".npmrc")),
        new("**/.yarnrc*", "yarn settings", e => !e.IsDirectory && e.Name.StartsWith(".yarnrc", StringComparison.OrdinalIgnoreCase)),
        new(".pnpmfile.cjs", "pnpm install hooks", File(".pnpmfile.cjs")),
        new("pnpm-workspace.yaml", "pnpm workspace layout", File("pnpm-workspace.yaml")),
        new("**/bun.lock*", "bun lock file", e => !e.IsDirectory && e.Name.StartsWith("bun.lock", StringComparison.OrdinalIgnoreCase)),
        new("nx.json", "nx workspace settings", File("nx.json")),
        new("**/project.json", "nx project settings (targets, bundle budgets)", File("project.json")),
        new("angular.json", "Angular workspace settings (bundle budgets)", File("angular.json")),
        new("turbo.json", "turbo pipeline", File("turbo.json")),
        new("lerna.json", "lerna settings", File("lerna.json")),
        new("tsconfig.base.json", "shared TypeScript compiler settings", e => !e.IsDirectory && e.Path.Equals("tsconfig.base.json", StringComparison.OrdinalIgnoreCase)),
        new("tsconfig.json", "root TypeScript compiler settings", e => !e.IsDirectory && e.Path.Equals("tsconfig.json", StringComparison.OrdinalIgnoreCase)),
        new("**/.eslintrc*", "lint rules", e => !e.IsDirectory && e.Name.StartsWith(".eslintrc", StringComparison.OrdinalIgnoreCase)),
        new("**/eslint.config.*", "lint rules", e => !e.IsDirectory && e.Name.StartsWith("eslint.config.", StringComparison.OrdinalIgnoreCase)),
        new("**/.prettierrc*", "formatter settings", e => !e.IsDirectory && e.Name.StartsWith(".prettierrc", StringComparison.OrdinalIgnoreCase)),
        new("**/prettier.config.*", "formatter settings", e => !e.IsDirectory && e.Name.StartsWith("prettier.config.", StringComparison.OrdinalIgnoreCase)),
        new("**/.lintstagedrc*", "pre-commit checks", e => !e.IsDirectory && e.Name.StartsWith(".lintstagedrc", StringComparison.OrdinalIgnoreCase)),
        new(".husky/**", "git hooks (.husky/ found)", TopFolder(".husky")),
        new(".nvmrc", "Node version pin", File(".nvmrc")),
        new(".node-version", "Node version pin", File(".node-version")),

        // Pipelines.
        new(".github/**", "CI and repository settings (.github/ found)", TopFolder(".github")),
        new(".azuredevops/**", "Azure DevOps settings (.azuredevops/ found)", TopFolder(".azuredevops")),
        new(".pipelines/**", "CI pipelines (.pipelines/ found)", TopFolder(".pipelines")),
        new(".circleci/**", "CI pipelines (.circleci/ found)", TopFolder(".circleci")),
        new("**/azure-pipelines*.yml", "Azure Pipelines definitions", NameLike("azure-pipelines", ".yml")),
        new("**/azure-pipelines*.yaml", "Azure Pipelines definitions", NameLike("azure-pipelines", ".yaml")),
        new(".gitlab-ci.yml", "CI pipeline", File(".gitlab-ci.yml")),
        new("Jenkinsfile", "CI pipeline", File("Jenkinsfile")),

        // Settings, configuration and secrets.
        new("**/appsettings*.json", "application settings (appsettings*.json found)", NameLike("appsettings", ".json"), "dotnet"),
        new("**/web.config", "web server settings", File("web.config"), "dotnet"),
        new("**/launchSettings.json", "launch profiles", File("launchSettings.json"), "dotnet"),
        new("**/.env*", "environment files", e => !e.IsDirectory && e.Name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)),
        new("**/*.pem", "key and certificate files", Ext(".pem")),
        new("**/*.pfx", "key and certificate files", Ext(".pfx")),
        new("**/*.key", "key files", Ext(".key")),

        // Databases and infrastructure.
        new("**/Migrations/**", "database migrations (Migrations/ found)", Folder("Migrations")),
        new("**/migrations/**", "database migrations (migrations/ found)", e => e.IsDirectory && e.Name == "migrations"),
        new("**/alembic/**", "database migrations (alembic/ found)", Folder("alembic")),
        new("**/*.tf", "Terraform files", Ext(".tf")),
        new("**/*.bicep", "Bicep files", Ext(".bicep")),
        new("**/Dockerfile*", "container images", e => !e.IsDirectory && e.Name.StartsWith("Dockerfile", StringComparison.OrdinalIgnoreCase)),
        new("**/docker-compose*.yml", "container setup", NameLike("docker-compose", ".yml")),
        new("infra/**", "infrastructure (infra/ found)", TopFolder("infra")),
        new("terraform/**", "infrastructure (terraform/ found)", TopFolder("terraform")),
        new("deploy/**", "deployment (deploy/ found)", TopFolder("deploy")),
        new("helm/**", "deployment (helm/ found)", TopFolder("helm")),
        new("k8s/**", "deployment (k8s/ found)", TopFolder("k8s")),
        new("charts/**", "deployment (charts/ found)", TopFolder("charts")),
    ];

    /// <summary>Patterns that are always listed: the agent must never touch its own rules, or authentication and secrets code.</summary>
    private static readonly (string Pattern, string Reason)[] Always =
    [
        (".claude/**", "agent settings, skills and rules: the agent must not change its own rules"),
        ("**/*Auth*/**", "authentication code and folders (convention; listed even when none exists yet)"),
        ("**/*Auth*.*", "authentication code (convention)"),
        ("**/*Security*/**", "security code and folders (convention)"),
        ("**/*Security*.*", "security code (convention)"),
        ("**/*Secret*/**", "secrets folders (convention)"),
        ("**/*Credential*/**", "credential folders (convention)"),
    ];

    /// <summary>
    /// The same convention for a repository without .NET: folders named exactly auth or security, because the
    /// name patterns above also catch ordinary UI components such as AuthButton.tsx or a SecuritySettings page.
    /// </summary>
    private static readonly (string Pattern, string Reason)[] AlwaysWithoutDotnet =
    [
        (".claude/**", "agent settings, skills and rules: the agent must not change its own rules"),
        ("**/auth/**", "authentication folders (convention; listed even when none exists yet)"),
        ("**/security/**", "security folders (convention)"),
        ("**/*Secret*/**", "secrets folders (convention)"),
        ("**/*Credential*/**", "credential folders (convention)"),
    ];

    public static IReadOnlyList<Detected> RiskPaths(FolderIndex index, IReadOnlyList<DetectedStack>? stacks = null)
    {
        // A repository whose only stacks are not .NET gets no .NET-only rules (a web.config of a static site is no .NET setting).
        var dotnet = stacks is null || stacks.Count == 0 || stacks.Any(s => s.Kind == "dotnet");
        var result = new List<Detected>();
        foreach (var (pattern, reason) in dotnet ? Always : AlwaysWithoutDotnet)
        {
            var present = pattern == ".claude/**" && index.DirectoryExists(".claude");
            var count = dotnet ? 0 : CountMatches(index, pattern);
            var evidence = (present ? ".claude/ found: " + reason : reason) + (dotnet ? string.Empty : $"; {Files(count)} match now");
            result.Add(new Detected(pattern, evidence, present ? Confidence.High : Confidence.Medium));
        }

        foreach (var rule in Rules.Where(r => r.Stack is null || dotnet))
        {
            var matches = index.Entries.Where(rule.Exists).ToList();
            if (matches.Count > 0)
            {
                var count = matches.Any(m => m.IsDirectory)
                    ? index.Files.Count(f => matches.Any(m => m.IsDirectory && f.Path.StartsWith(m.Path + "/", StringComparison.OrdinalIgnoreCase)))
                    : matches.Count;
                result.Add(new Detected(rule.Pattern, $"{rule.Reason}, for example {matches[0].Path} ({Files(count)} match)", Confidence.High));
            }
        }

        return [.. result.DistinctBy(d => d.Value, StringComparer.Ordinal)];
    }

    private static int CountMatches(FolderIndex index, string pattern)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddInclude(pattern);
        if (pattern.StartsWith("**/", StringComparison.Ordinal))
        {
            matcher.AddInclude(pattern[3..]);
        }

        return index.Files.Count(f => matcher.Match(f.Path).HasMatches);
    }

    private static string Files(int count) => count == 1 ? "1 file" : $"{count} files";

    private sealed record ContextRule(string Path, bool Folder, string Reason, Confidence Confidence);

    private static readonly ContextRule[] ContextRules =
    [
        new("CLAUDE.md", false, "project instructions for Claude Code", Confidence.High),
        new("AGENTS.md", false, "project instructions for coding agents", Confidence.High),
        new(".claude/rules", true, "rule documents for Claude Code", Confidence.High),
        new(".claude/skills", true, "Claude Code skills of the project", Confidence.Medium),
        new(".github/copilot-instructions.md", false, "project instructions for coding assistants", Confidence.Medium),
        new(".github/instructions", true, "path-specific instructions for GitHub Copilot", Confidence.Medium),
        new(".cursorrules", false, "project rules for Cursor", Confidence.Medium),
        new(".cursor/rules", true, "project rules for Cursor", Confidence.Medium),
        new(".windsurfrules", false, "project rules for Windsurf", Confidence.Medium),
        new(".windsurf/rules", true, "project rules for Windsurf", Confidence.Medium),
        new(".clinerules", false, "project rules for Cline", Confidence.Medium),
        new(".clinerules", true, "project rules for Cline", Confidence.Medium),
        new("docs/decisions", true, "decision records", Confidence.Medium),
        new("docs/adr", true, "architecture decision records", Confidence.Medium),
        new("docs/architecture", true, "architecture documents", Confidence.Medium),
        new("docs/rules", true, "project rules", Confidence.Medium),
        new("docs/ARCHITECTURE.md", false, "architecture overview", Confidence.Medium),
        new("ARCHITECTURE.md", false, "architecture overview", Confidence.Medium),
        new("DECISIONS.md", false, "decision log", Confidence.Medium),
        new("DESIGN.md", false, "design notes", Confidence.Medium),
        new("CONTRIBUTING.md", false, "contribution rules", Confidence.Low),
    ];

    /// <summary>Most lines of a context document shown as its preview.</summary>
    public const int PreviewLines = 5;

    /// <summary>Most characters of a context document's preview.</summary>
    public const int PreviewChars = 300;

    /// <summary>
    /// Rule and context documents of the repository, read from <paramref name="index"/> (the base commit when the index
    /// was built from one). A rules document's imports (<c>@path/to/file.md</c>) are listed too, one level deep only.
    /// Every entry has its size and a short preview; none is selected, that is for a person to do.
    /// </summary>
    public static IReadOnlyList<ContextDocument> Context(FolderIndex index, List<string> warnings)
    {
        var found = new List<(string Path, bool Folder, string Reason, Confidence Confidence, long Size)>();
        foreach (var rule in ContextRules)
        {
            if (rule.Folder ? index.DirectoryExists(rule.Path) : index.FileExists(rule.Path))
            {
                var size = rule.Folder
                    ? FilesUnder(index, rule.Path).Sum(f => f.Length)
                    : index.Entries.First(e => !e.IsDirectory && e.Path.Equals(rule.Path, StringComparison.OrdinalIgnoreCase)).Length;
                found.Add((rule.Path, rule.Folder, rule.Reason, rule.Confidence, size));
            }
        }

        // CLAUDE.md and AGENTS.md files of sub-projects (a monorepo keeps one per package).
        foreach (var nested in index.Files.Where(f => (f.NameIs("CLAUDE.md") || f.NameIs("AGENTS.md")) && f.Parent != "." && f.Path.Count(c => c == '/') <= 2
            && !f.Path.StartsWith(".claude/", StringComparison.OrdinalIgnoreCase)))
        {
            found.Add((nested.Path, false, "project instructions of a sub-project", Confidence.Medium, nested.Length));
        }

        var documents = new List<(string Path, bool Folder, string Reason, Confidence Confidence, long Size, string Preview, string? ImportedBy)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var imports = new List<(string Path, string ImportedBy, string Line)>();
        foreach (var (path, folder, reason, confidence, size) in found)
        {
            if (!seen.Add(path))
            {
                continue;
            }

            if (folder)
            {
                documents.Add((path, true, reason, confidence, size, FolderPreview(index, path), null));
                continue;
            }

            var text = index.Read(path);
            documents.Add((path, false, reason, confidence, size, Preview(text), null));
            imports.AddRange(Imports(index, path, text).Select(i => (i.Path, path, i.Line)));
        }

        // Imported files are listed after the documents that import them; their own imports are not followed.
        foreach (var (path, importedBy, line) in imports)
        {
            if (!seen.Add(path))
            {
                continue;
            }

            var entry = index.Files.First(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            documents.Add((entry.Path, false, $"imported by {importedBy} ({line})", Confidence.Medium, entry.Length, Preview(index.Read(entry.Path)), importedBy));
        }

        var result = new List<ContextDocument>();
        long total = 0;
        foreach (var (path, _, reason, confidence, size, preview, importedBy) in documents)
        {
            total += size;
            var over = total > ContextBudgetBytes;
            var evidence = FormattableString.Invariant($"{reason} ({size / 1024.0:0.#} KB)") + (over ? "; over the 40 KB prompt budget, so only the first documents are read" : string.Empty);
            result.Add(new ContextDocument(path, evidence, over ? Confidence.Low : confidence, size, preview, importedBy));
        }

        if (total > ContextBudgetBytes)
        {
            warnings.Add($"The context documents together are about {total / 1024} KB; the agents read about 40 KB. Keep only the rule documents that matter.");
        }

        return result;
    }

    private static IEnumerable<IndexEntry> FilesUnder(FolderIndex index, string folder) =>
        index.Files.Where(f => f.Path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));

    /// <summary>The first non-empty lines of a text, cut to <see cref="PreviewChars"/> characters.</summary>
    public static string Preview(string text)
    {
        if (text.Contains('\0', StringComparison.Ordinal))
        {
            return "(binary file)";
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .Select(l => l.TrimEnd())
            .Where(l => l.Length > 0)
            .Take(PreviewLines);
        var preview = string.Join('\n', lines);
        return preview.Length > PreviewChars ? preview[..PreviewChars].TrimEnd() + "..." : preview;
    }

    private static string FolderPreview(FolderIndex index, string folder)
    {
        var files = FilesUnder(index, folder).Select(f => f.Path[(folder.Length + 1)..]).ToList();
        var preview = $"{Files(files.Count)}: {string.Join(", ", files.Take(PreviewLines))}{(files.Count > PreviewLines ? ", ..." : string.Empty)}";
        return preview.Length > PreviewChars ? preview[..PreviewChars] + "..." : preview;
    }

    /// <summary>
    /// The files a rules document imports with <c>@path</c> (Claude Code's import syntax), relative to the document's
    /// folder, that exist in the index. Lines inside code blocks and paths outside the repository are ignored.
    /// </summary>
    private static IEnumerable<(string Path, string Line)> Imports(FolderIndex index, string document, string text)
    {
        var folder = document.Contains('/', StringComparison.Ordinal) ? document[..document.LastIndexOf('/')] : string.Empty;
        var inCode = false;
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }

            if (inCode)
            {
                continue;
            }

            foreach (System.Text.RegularExpressions.Match match in ImportPattern.Matches(line))
            {
                var target = match.Groups["path"].Value.TrimEnd('.', ',', ';', ':', ')');
                if (Resolve(folder, target) is { } path && index.FileExists(path) && !path.Equals(document, StringComparison.OrdinalIgnoreCase))
                {
                    yield return (path, line.Length > 80 ? line[..80] + "..." : line);
                }
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex ImportPattern =
        new(@"(?<![\w`@/])@(?<path>[A-Za-z0-9_.\-/]+\.[A-Za-z0-9]+)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A path relative to <paramref name="folder"/> made relative to the repository root, or null when it leaves it.</summary>
    private static string? Resolve(string folder, string target)
    {
        if (target.StartsWith('/'))
        {
            return null; // an absolute path on the person's machine, not a file of the repository
        }

        var parts = new List<string>();
        foreach (var segment in (folder + "/" + target).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (parts.Count == 0)
                {
                    return null;
                }

                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(segment);
        }

        return parts.Count == 0 ? null : string.Join('/', parts);
    }
}
