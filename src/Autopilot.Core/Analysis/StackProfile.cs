using System.Text.Json;

namespace Autopilot.Core.Analysis;

/// <summary>What <see cref="StackProfile"/> says about one folder, for doctor and the setup checks.</summary>
public sealed partial class StackFacts
{
    private readonly FolderIndex _index;

    internal StackFacts(FolderIndex index)
    {
        _index = index;
        Stacks = StackDetector.Detect(index);
        AgentCommands = StackProfile.AgentCommands(index, Stacks);
    }

    public IReadOnlyList<DetectedStack> Stacks { get; }

    public IReadOnlyList<Detected> AgentCommands { get; }
}

/// <summary>
/// What a stack needs beyond its build and test commands: the shell commands the implementer may run, the patterns
/// that mark a test file, and the tools that must be installed. Everything is derived from the files in the folder
/// (package.json, lock files, tsconfig, solution files), never from a fixed .NET list. A .NET-only folder gets
/// exactly the old defaults, so its behaviour does not change.
/// </summary>
public static partial class StackProfile
{
    /// <summary>Reads a folder once (no git, no network) for the checks that compare the settings with the stack.</summary>
    public static StackFacts Read(string folder) => new(FolderIndex.Build(folder));

    /// <summary>The read-only git commands every implementer may run.</summary>
    public static IReadOnlyList<string> GitCommands { get; } = ["git diff", "git status"];

    private static readonly string[] JsTools = ["tsc", "eslint", "prettier", "vitest", "jest", "playwright", "cypress", "nx", "turbo", "lerna", "vue-tsc", "biome"];

    /// <summary>Shell command prefixes the implementer may run, each with the reason it is there.</summary>
    internal static IReadOnlyList<Detected> AgentCommands(FolderIndex index, IReadOnlyList<DetectedStack> stacks)
    {
        var found = new Dictionary<string, Detected>(StringComparer.Ordinal);
        void Add(string command, string evidence, Confidence confidence = Confidence.High) => found.TryAdd(command, new Detected(command, evidence, confidence));

        var kinds = stacks.Select(s => s.Kind).ToHashSet(StringComparer.Ordinal);
        if (kinds.Count == 0 || kinds.Contains("dotnet"))
        {
            var why = kinds.Count == 0 ? "No stack was recognised, so the .NET default is kept" : "A .NET solution or project file";
            Add("dotnet build", why, kinds.Count == 0 ? Confidence.Low : Confidence.High);
            Add("dotnet test", why, kinds.Count == 0 ? Confidence.Low : Confidence.High);
        }

        foreach (var stack in stacks.Where(s => s.Kind == "node"))
        {
            var d = stack.Path;
            var manifest = Rel(d, "package.json");
            var node = ReadManifest(index, manifest);
            var manager = PackageManager(index, d, node);
            var managerWhy = $"{manifest} with {ManagerEvidence(index, d, manager)}";
            switch (manager)
            {
                case "pnpm":
                    Add("pnpm install", managerWhy);
                    Add("pnpm run", $"{managerWhy}; runs the scripts in {manifest}");
                    Add("pnpm test", managerWhy);
                    Add("pnpm exec", $"{managerWhy}; runs a tool installed in node_modules");
                    if (d != ".")
                    {
                        Add($"pnpm --dir {d}", $"{managerWhy}; the package is in {d}/");
                    }

                    break;
                case "yarn":
                    Add("yarn install", managerWhy);
                    Add("yarn run", $"{managerWhy}; runs the scripts in {manifest}");
                    Add("yarn test", managerWhy);
                    if (d != ".")
                    {
                        Add($"yarn --cwd {d}", $"{managerWhy}; the package is in {d}/");
                    }

                    break;
                default:
                    Add("npm ci", managerWhy);
                    Add("npm install", managerWhy);
                    Add("npm run", $"{managerWhy}; runs the scripts in {manifest}");
                    Add("npm test", managerWhy);
                    break;
            }

            Add("node", $"{manifest}: a Node project");
            var scripts = node.Scripts.Where(s => s is "lint" or "typecheck" or "type-check" or "check" or "format" or "test:unit" or "test:e2e" or "e2e").ToList();
            foreach (var script in scripts)
            {
                var line = manager switch { "pnpm" => $"pnpm run {script}", "yarn" => $"yarn {script}", _ => $"npm run {script}" };
                Add(line, $"{manifest} defines the \"{script}\" script");
            }

            foreach (var tool in JsTools.Where(t => node.Dependencies.Contains(t) || (t == "tsc" && (node.Dependencies.Contains("typescript") || index.FileExists(Rel(d, "tsconfig.json")))) || ToolConfigExists(index, d, t)))
            {
                var line = manager switch { "pnpm" => $"pnpm exec {tool}", "yarn" => $"yarn {tool}", _ => $"npx {tool}" };
                var evidence = tool == "tsc" && index.FileExists(Rel(d, "tsconfig.json")) ? $"{Rel(d, "tsconfig.json")} exists (type check)" : $"{manifest} or a config file names {tool}";
                Add(line, evidence);
            }
        }

        if (kinds.Contains("python"))
        {
            Add("python -m pytest", "A Python project file");
            Add("python -m unittest", "A Python project file");
            Add("python -m compileall", "A Python project file");
        }

        if (kinds.Contains("go"))
        {
            Add("go build", "go.mod");
            Add("go test", "go.mod");
            Add("go vet", "go.mod");
        }

        if (kinds.Contains("rust"))
        {
            Add("cargo build", "Cargo.toml");
            Add("cargo test", "Cargo.toml");
            Add("cargo clippy", "Cargo.toml");
        }

        if (kinds.Contains("maven"))
        {
            Add("mvn", "pom.xml");
        }

        if (kinds.Contains("gradle"))
        {
            Add("gradle", "The Gradle build file");
        }

        foreach (var git in GitCommands)
        {
            Add(git, "Read-only git commands, for every project");
        }

        return [.. found.Values];
    }

    private static string PackageManager(FolderIndex index, string d, NodeManifest node)
    {
        if (node.PackageManager is { } pm)
        {
            var name = pm.Split('@')[0];
            if (name is "npm" or "pnpm" or "yarn")
            {
                return name;
            }
        }

        return index.FileExists(Rel(d, "pnpm-lock.yaml")) || index.FileExists("pnpm-lock.yaml") ? "pnpm"
            : index.FileExists(Rel(d, "yarn.lock")) || index.FileExists("yarn.lock") ? "yarn"
            : "npm";
    }

    private static string ManagerEvidence(FolderIndex index, string d, string manager)
    {
        var lockFile = manager switch { "pnpm" => "pnpm-lock.yaml", "yarn" => "yarn.lock", _ => "package-lock.json" };
        return index.FileExists(Rel(d, lockFile)) ? $"lock file {Rel(d, lockFile)} ({manager})"
            : index.FileExists(lockFile) ? $"lock file {lockFile} ({manager})"
            : manager == "npm" ? "no lock file (npm, the default)" : $"the packageManager field ({manager})";
    }

    private static bool ToolConfigExists(FolderIndex index, string d, string tool) => tool switch
    {
        "nx" => index.FileExists(Rel(d, "nx.json")),
        "turbo" => index.FileExists(Rel(d, "turbo.json")),
        "lerna" => index.FileExists(Rel(d, "lerna.json")),
        "eslint" => index.FilesIn(d, f => f.Name.StartsWith(".eslintrc", StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith("eslint.config.", StringComparison.OrdinalIgnoreCase)).Any(),
        "playwright" => index.FilesIn(d, f => f.Name.StartsWith("playwright.config.", StringComparison.OrdinalIgnoreCase)).Any(),
        "vitest" => index.FilesIn(d, f => f.Name.StartsWith("vitest.config.", StringComparison.OrdinalIgnoreCase)).Any(),
        "jest" => index.FilesIn(d, f => f.Name.StartsWith("jest.config.", StringComparison.OrdinalIgnoreCase)).Any(),
        _ => false,
    };

    private sealed record NodeManifest(IReadOnlySet<string> Scripts, IReadOnlySet<string> Dependencies, IReadOnlyDictionary<string, string> Engines, string? PackageManager);

    private static NodeManifest ReadManifest(FolderIndex index, string manifest)
    {
        var scripts = new HashSet<string>(StringComparer.Ordinal);
        var dependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var engines = new Dictionary<string, string>(StringComparer.Ordinal);
        string? packageManager = null;
        try
        {
            using var doc = JsonDocument.Parse(index.Read(manifest), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("scripts", out var s) && s.ValueKind == JsonValueKind.Object)
                {
                    scripts.UnionWith(s.EnumerateObject().Select(p => p.Name));
                }

                foreach (var group in new[] { "dependencies", "devDependencies" })
                {
                    if (root.TryGetProperty(group, out var g) && g.ValueKind == JsonValueKind.Object)
                    {
                        dependencies.UnionWith(g.EnumerateObject().Select(p => p.Name.StartsWith("@playwright/", StringComparison.Ordinal) ? "playwright" : p.Name));
                    }
                }

                if (root.TryGetProperty("engines", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in e.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
                    {
                        engines[p.Name] = p.Value.GetString()!;
                    }
                }

                if (root.TryGetProperty("packageManager", out var pm) && pm.ValueKind == JsonValueKind.String)
                {
                    packageManager = pm.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // An unreadable manifest gives an empty profile; the stack detector already warns about it.
        }
        catch (IOException)
        {
            // Same as an unreadable manifest: an empty profile.
        }

        return new NodeManifest(scripts, dependencies, engines, packageManager);
    }

    private static string Rel(string folder, string name) => folder == "." ? name : folder + "/" + name;
}
