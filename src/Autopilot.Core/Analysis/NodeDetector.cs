using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Analysis;

/// <summary>
/// What a Node folder says about itself: the package manager (from the manifest or the lock file), the workspace
/// tool (nx, turbo or lerna), the scripts and the workspace folders. The commands follow from it.
/// </summary>
internal sealed partial record NodeProject(
    string Folder,
    string Manager,
    string ManagerEvidence,
    string? Tool,
    IReadOnlyDictionary<string, string> Scripts,
    IReadOnlyList<(string Glob, string From)> Workspaces)
{
    /// <summary>Script names that run a linter, a type check and a formatter check, best first.</summary>
    public static readonly IReadOnlyList<(string Kind, string[] Names)> CheckScripts =
    [
        ("lint", ["lint"]),
        ("type check", ["typecheck", "type-check", "check-types", "types:check", "tsc"]),
        ("format check", ["format:check", "format-check", "check-format", "prettier:check", "lint:format"]),
    ];

    public static NodeProject? Read(FolderIndex index, string d)
    {
        var manifest = Rel(d, "package.json");
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(index.Read(manifest), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }

        var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
        var workspaces = new List<(string, string)>();
        string? packageManager = null;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("scripts", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in s.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
                {
                    scripts[p.Name] = p.Value.GetString() ?? string.Empty;
                }
            }

            if (root.TryGetProperty("workspaces", out var w))
            {
                var list = w.ValueKind == JsonValueKind.Object && w.TryGetProperty("packages", out var packages) ? packages : w;
                if (list.ValueKind == JsonValueKind.Array)
                {
                    workspaces.AddRange(list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => (e.GetString()!, manifest + " workspaces")));
                }
            }

            if (root.TryGetProperty("packageManager", out var pm) && pm.ValueKind == JsonValueKind.String)
            {
                packageManager = pm.GetString();
            }
        }

        var pnpmWorkspace = Rel(d, "pnpm-workspace.yaml");
        if (index.FileExists(pnpmWorkspace))
        {
            workspaces.AddRange(YamlListItem().Matches(index.Read(pnpmWorkspace)).Select(m => (m.Groups["glob"].Value, pnpmWorkspace)));
        }

        var lerna = Rel(d, "lerna.json");
        if (index.FileExists(lerna))
        {
            try
            {
                using var doc = JsonDocument.Parse(index.Read(lerna));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("packages", out var p) && p.ValueKind == JsonValueKind.Array)
                {
                    workspaces.AddRange(p.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => (e.GetString()!, lerna)));
                }
            }
            catch (JsonException)
            {
                // A broken lerna.json adds no workspaces; the other workspace sources still count.
            }
        }

        var (manager, managerEvidence) = FindManager(index, d, packageManager);
        var tool = index.FileExists(Rel(d, "nx.json")) ? "nx" : index.FileExists(Rel(d, "turbo.json")) ? "turbo" : index.FileExists(lerna) ? "lerna" : null;
        return new NodeProject(d, manager, managerEvidence, tool, scripts, workspaces);
    }

    private static (string Manager, string Evidence) FindManager(FolderIndex index, string d, string? packageManager)
    {
        var declared = packageManager?.Split('@')[0].Trim();
        if (declared is "npm" or "pnpm" or "yarn" or "bun")
        {
            return (declared, $"the packageManager field of {Rel(d, "package.json")} names {declared}");
        }

        foreach (var (file, manager) in new[] { ("pnpm-lock.yaml", "pnpm"), ("yarn.lock", "yarn"), ("bun.lock", "bun"), ("bun.lockb", "bun"), ("package-lock.json", "npm") })
        {
            foreach (var path in new[] { Rel(d, file), file }.Distinct(StringComparer.Ordinal))
            {
                if (index.FileExists(path))
                {
                    return (manager, $"lock file {path}");
                }
            }
        }

        return ("npm", "no lock file, so npm");
    }

    public bool HasLock(FolderIndex index) =>
        Manager != "npm" || index.FileExists(Rel(Folder, "package-lock.json")) || index.FileExists("package-lock.json");

    /// <summary>The install command for a clean checkout.</summary>
    public string Install(FolderIndex index)
    {
        var d = Folder;
        var berry = index.FileExists(Rel(d, ".yarnrc.yml")) || index.FileExists(".yarnrc.yml");
        return Manager switch
        {
            "pnpm" => d == "." ? "pnpm install --frozen-lockfile" : $"pnpm --dir {d} install --frozen-lockfile",
            "yarn" => (d == "." ? "yarn" : $"yarn --cwd {d}") + (berry ? " install --immutable" : " install --frozen-lockfile"),
            "bun" => d == "." ? "bun install --frozen-lockfile" : $"bun install --frozen-lockfile --cwd {d}",
            _ => d == "." ? (HasLock(index) ? "npm ci" : "npm install") : $"npm {(HasLock(index) ? "ci" : "install")} --prefix {d}",
        };
    }

    /// <summary>The command that runs one script of the manifest.</summary>
    public string Run(string script) => Manager switch
    {
        "pnpm" => Folder == "." ? $"pnpm run {script}" : $"pnpm --dir {Folder} run {script}",
        "yarn" => Folder == "." ? $"yarn {script}" : $"yarn --cwd {Folder} {script}",
        "bun" => Folder == "." ? $"bun run {script}" : $"bun run --cwd {Folder} {script}",
        _ => Folder == "." ? $"npm run {script}" : $"npm run {script} --prefix {Folder}",
    };

    /// <summary>The test script, which npm, pnpm and yarn run with "&lt;manager&gt; test".</summary>
    public string RunTest() => Folder == "." && Manager != "bun" ? Manager + " test" : Manager == "npm" ? $"npm test --prefix {Folder}" : Run("test");

    /// <summary>A target of every project in the workspace, run by the workspace tool.</summary>
    public string? ToolRun(string target, bool affected = false)
    {
        var exec = Manager switch { "pnpm" => "pnpm exec", "yarn" => "yarn", "bun" => "bunx", _ => "npx" };
        var cd = Folder == "." ? string.Empty : $"cd {Folder} && ";
        return Tool switch
        {
            "nx" => cd + (affected ? $"{exec} nx affected -t {target}" : $"{exec} nx run-many -t {target}"),
            "turbo" => cd + $"{exec} turbo run {target}" + (affected ? " --affected" : string.Empty),
            "lerna" => cd + $"{exec} lerna run {target}" + (affected ? " --since" : string.Empty),
            _ => null,
        };
    }

    public string? Script(string name) => Scripts.TryGetValue(name, out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    /// <summary>
    /// True when a root script only hands one target to nx or the Angular CLI without a project name
    /// ("nx build", "ng test"): that runs the default project only, not the whole workspace.
    /// </summary>
    public bool ForwardsWithoutProject(string script, string target) =>
        Tool == "nx" && ForwardScript().Match(script.Trim()) is { Success: true } m && m.Groups["target"].Value == target;

    /// <summary>The literal folder of each workspace glob ("apps/*" is apps), without exclusions.</summary>
    public IEnumerable<(string Folder, string Glob, string From)> WorkspaceFolders()
    {
        foreach (var (glob, from) in Workspaces)
        {
            if (glob.StartsWith('!'))
            {
                continue;
            }

            var literal = string.Join('/', glob.Trim().TrimStart('.', '/').Split('/').TakeWhile(s => s.Length > 0 && s.IndexOfAny(['*', '?', '{', '[']) < 0));
            if (literal.Length > 0)
            {
                yield return (Rel(Folder, literal), glob, from);
            }
        }
    }

    public static string Format(string text, params object[] args) => string.Format(CultureInfo.InvariantCulture, text, args);

    private static string Rel(string folder, string name) => folder == "." ? name : folder + "/" + name;

    [GeneratedRegex(@"^\s*-\s*['""]?(?<glob>[^'""#\s]+)['""]?", RegexOptions.Multiline)]
    private static partial Regex YamlListItem();

    [GeneratedRegex(@"^(npx\s+)?(nx|ng)\s+(run\s+)?(?<target>[\w:-]+)$")]
    private static partial Regex ForwardScript();
}
