using System.Text.RegularExpressions;

namespace Autopilot.Core.Analysis;

/// <summary>Finds the stacks in a folder and the build and test commands, and writable paths that fit them.</summary>
internal static class StackDetector
{
    private static readonly string[] KindOrder = ["dotnet", "node", "python", "go", "rust", "maven", "gradle"];

    private static readonly string[] SourceFolders = ["src", "lib", "libs", "app", "apps", "packages", "projects", "components", "pages", "cmd", "internal", "pkg"];

    private static readonly string[] TestFolders = ["tests", "test", "__tests__", "spec", "e2e"];

    /// <summary>The commands of one stack. Null means that stack has no such command.</summary>
    private sealed record StackCommands(Detected? Build, Detected? Test, IReadOnlyList<Detected>? Checks = null);

    public static IReadOnlyList<DetectedStack> Detect(FolderIndex index)
    {
        var stacks = new List<DetectedStack>();

        var solutions = index.Files.Where(f => f.HasExtension(".sln") || f.HasExtension(".slnx")).ToList();
        if (solutions.Count > 0)
        {
            AddTopmost(stacks, "dotnet", solutions);
        }
        else
        {
            var projects = index.Files.Where(IsDotnetProject).ToList();
            if (projects.Count > 0)
            {
                stacks.Add(new DetectedStack("dotnet", ".", $"{projects.Count} project file(s) such as {projects[0].Path}, no solution file"));
            }
        }

        AddTopmost(stacks, "node", [.. index.Files.Where(f => f.NameIs("package.json"))]);
        AddWebSubfolders(index, stacks);
        AddTopmost(stacks, "python", [.. index.Files.Where(f => f.NameIs("pyproject.toml") || f.NameIs("setup.py") || f.NameIs("setup.cfg") || IsRequirements(f))]);
        AddTopmost(stacks, "go", [.. index.Files.Where(f => f.NameIs("go.mod"))]);
        AddTopmost(stacks, "rust", [.. index.Files.Where(f => f.NameIs("Cargo.toml"))]);
        AddTopmost(stacks, "maven", [.. index.Files.Where(f => f.NameIs("pom.xml"))]);
        AddTopmost(stacks, "gradle", [.. index.Files.Where(f => f.NameIs("build.gradle") || f.NameIs("build.gradle.kts"))]);

        return [.. stacks.OrderBy(s => s.Path == "." ? 0 : 1).ThenBy(s => Array.IndexOf(KindOrder, s.Kind)).ThenBy(s => s.Path, StringComparer.Ordinal)];
    }

    /// <summary>
    /// A root package.json hides every package.json below it from <see cref="AddTopmost"/>. A subfolder that the root does not list as
    /// a workspace (a React app in web/ next to a .NET API) is a stack of its own, so its folder reaches the writable paths.
    /// </summary>
    private static void AddWebSubfolders(FolderIndex index, List<DetectedStack> stacks)
    {
        if (!stacks.Any(s => s.Kind == "node" && s.Path == ".") || NodeProject.Read(index, ".") is not { } root)
        {
            return;
        }

        var workspaces = root.WorkspaceFolders().Select(w => w.Folder).ToList();
        var below = index.Files
            .Where(f => f.NameIs("package.json") && f.Parent != "." && !f.Path.Split('/').Any(part => NotCodeFolders.Contains(part, StringComparer.OrdinalIgnoreCase) || part.StartsWith('.')))
            .Where(f => !workspaces.Any(w => f.Parent == w || f.Parent.StartsWith(w + "/", StringComparison.Ordinal)))
            .ToList();
        var folders = below.GroupBy(f => f.Parent).OrderBy(g => g.Key.Count(c => c == '/')).ThenBy(g => g.Key, StringComparer.Ordinal);
        var kept = new List<string>();
        foreach (var group in folders)
        {
            if (kept.Any(k => group.Key.StartsWith(k + "/", StringComparison.Ordinal)))
            {
                continue;
            }

            kept.Add(group.Key);
            stacks.Add(new DetectedStack("node", group.Key, "package.json below the root package.json, not one of its workspaces"));
        }
    }

    /// <summary>True when the root package.json has build and test scripts that also run another detected stack (a dotnet call, or the other stack's folder).</summary>
    private static bool RootScriptsCoverOtherStacks(FolderIndex index, IReadOnlyList<DetectedStack> stacks)
    {
        if (NodeProject.Read(index, ".") is not { } root || root.Script("build") is not { } build || root.Script("test") is not { } test)
        {
            return false;
        }

        var text = build + " " + test;
        return stacks.Where(s => !(s.Kind == "node" && s.Path == ".")).Any(s =>
            (s.Path != "." && text.Contains(s.Path, StringComparison.Ordinal))
            || (s.Kind == "dotnet" && text.Contains("dotnet", StringComparison.OrdinalIgnoreCase))
            || (s.Kind == "python" && text.Contains("pytest", StringComparison.OrdinalIgnoreCase))
            || (s.Kind == "go" && text.Contains("go test", StringComparison.OrdinalIgnoreCase))
            || (s.Kind == "rust" && text.Contains("cargo", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Build and test commands: those of the primary stack, with the other stacks' commands as alternatives.</summary>
    public static (Detected? Build, Detected? Test, IReadOnlyList<Detected> Checks) Commands(FolderIndex index, IReadOnlyList<DetectedStack> stacks, List<string> warnings)
    {
        if (stacks.Count == 0)
        {
            return (null, null, []);
        }

        var all = stacks.Select(s => (Stack: s, Commands: For(index, s, warnings))).ToList();
        // A root package.json whose scripts run both stacks is the project's own entry point: it leads.
        if (all.Count > 1 && all[0].Stack.Kind != "node" && RootScriptsCoverOtherStacks(index, stacks))
        {
            var root = all.First(a => a.Stack.Kind == "node" && a.Stack.Path == ".");
            all.Remove(root);
            all.Insert(0, (root.Stack, root.Commands with
            {
                Build = root.Commands.Build is { } b ? b with { Evidence = b.Evidence + "; the root scripts run the other stacks too" } : null,
                Test = root.Commands.Test is { } t ? t with { Evidence = t.Evidence + "; the root scripts run the other stacks too" } : null,
            }));
        }

        var primary = all[0];
        var mixed = all.Count > 1;
        var rootLeads = mixed && primary.Stack.Kind == "node" && primary.Stack.Path == "." && RootScriptsCoverOtherStacks(index, stacks);
        Detected? Finish(Detected? chosen, Func<StackCommands, Detected?> pick)
        {
            if (!mixed)
            {
                return chosen;
            }

            if (rootLeads)
            {
                // A root package.json whose scripts already run the others leads unchanged; they are not chained a second time.
                if (chosen is null)
                {
                    return null;
                }

                var others = all.Skip(1).Select(a => pick(a.Commands)).Where(d => d is not null).Select(d => d!.Value).Distinct().ToList();
                var rootConfidence = chosen.Confidence == Confidence.High ? Confidence.Medium : chosen.Confidence;
                return chosen with { Confidence = rootConfidence, Alternatives = [.. (chosen.Alternatives ?? []).Concat(others).Distinct()] };
            }

            // Several stacks: one line, "a && b && c". Each command already names its own folder (a path, --prefix,
            // -C, ...). The shell that runs the line (cmd or /bin/sh, see ADR 0038) supports && and stops at the first failure.
            var parts = all.Select(a => (a.Stack, Command: pick(a.Commands))).Where(p => p.Command is not null).ToList();
            if (parts.Count == 0)
            {
                return null;
            }

            if (parts.Count == 1)
            {
                return parts[0].Command;
            }

            var value = string.Join(" && ", parts.Select(p => p.Command!.Value));
            var confidence = parts.Min(p => p.Command!.Confidence);
            if (confidence == Confidence.High)
            {
                confidence = Confidence.Medium;
            }

            var evidence = "More than one stack, chained with && in this order: " + string.Join("; ", parts.Select(p => $"{p.Stack.Kind} in {Display(p.Stack.Path)}: {p.Command!.Evidence}"));
            return new Detected(value, evidence, confidence);
        }

        return (Finish(primary.Commands.Build, c => c.Build), Finish(primary.Commands.Test, c => c.Test), primary.Commands.Checks ?? []);
    }

    /// <summary>Top folders of a Node repository that are never code the agent writes.</summary>
    private static readonly string[] NotCodeFolders = ["node_modules", "dist", "build", "coverage", "out", "tmp"];

    /// <summary>Source and test folders for every stack. For a Node repository the top folders left out are named in a warning.</summary>
    public static IReadOnlyList<Detected> WritablePaths(FolderIndex index, IReadOnlyList<DetectedStack> stacks, List<string>? warnings = null)
    {
        var result = WritablePathsCore(index, stacks);
        if (warnings is not null && stacks.Any(s => s.Kind == "node" && s.Path == "."))
        {
            var skipped = index.Directories
                .Where(e => !e.Path.Contains('/', StringComparison.Ordinal) && !e.Name.StartsWith('.') && !NotCodeFolders.Contains(e.Name, StringComparer.OrdinalIgnoreCase))
                .Where(e => !result.Any(p => p.Value.StartsWith(e.Path + "/", StringComparison.OrdinalIgnoreCase)))
                .Select(e => e.Path + "/")
                .ToList();
            if (skipped.Count > 0)
            {
                warnings.Add($"Top folders not proposed as writable: {string.Join(", ", skipped)}. Add them in the Paths step if the agent should change code there.");
            }
        }

        return result;
    }

    private static IReadOnlyList<Detected> WritablePathsCore(FolderIndex index, IReadOnlyList<DetectedStack> stacks)
    {
        var found = new Dictionary<string, Detected>(StringComparer.OrdinalIgnoreCase);
        void Add(string pattern, string evidence, Confidence confidence) => found.TryAdd(pattern, new Detected(pattern, evidence, confidence));

        foreach (var stack in stacks)
        {
            var d = stack.Path;
            if (stack.Kind == "node" && NodeProject.Read(index, d) is { } node)
            {
                // Workspace folders (package.json workspaces, pnpm-workspace.yaml, lerna.json): every project lives there.
                foreach (var (folder, glob, from) in node.WorkspaceFolders())
                {
                    if (index.DirectoryExists(folder))
                    {
                        Add($"{folder}/**", $"Workspace folder {folder}/ (\"{glob}\" in {from})", Confidence.High);
                    }
                }
            }

            foreach (var folder in SourceFolders.Concat(TestFolders))
            {
                if (index.DirectoryExists(Rel(d, folder)) && AppliesTo(stack.Kind, folder))
                {
                    var kind = TestFolders.Contains(folder) ? "test" : "source";
                    Add($"{Rel(d, folder)}/**", $"Conventional {kind} folder {Rel(d, folder)}/ in the {stack.Kind} stack", Confidence.High);
                }
            }

            if (stack.Kind == "dotnet")
            {
                if (!found.Keys.Any(k => k.StartsWith(Rel(d, "src") + "/", StringComparison.OrdinalIgnoreCase) || k.StartsWith(Rel(d, "tests") + "/", StringComparison.OrdinalIgnoreCase) || k.StartsWith(Rel(d, "test") + "/", StringComparison.OrdinalIgnoreCase)))
                {
                    AddProjectFolders(index, d, Add);
                }
            }
            else if (stack.Kind == "python")
            {
                foreach (var init in index.Files.Where(f => f.NameIs("__init__.py") && f.Parent != "." && ParentFolder(f.Parent) == d))
                {
                    if (!SourceFolders.Concat(TestFolders).Contains(init.Parent[(init.Parent.LastIndexOf('/') + 1)..]))
                    {
                        Add($"{init.Parent}/**", $"Python package folder ({init.Path} exists)", Confidence.High);
                    }
                }
            }
        }

        return [.. found.Values];
    }

    private static bool AppliesTo(string kind, string folder) => kind switch
    {
        // "packages", "components" and "pages" only mean something to a node project; "cmd", "internal" and "pkg" to Go.
        "node" => true,
        "go" => folder is "cmd" or "internal" or "pkg" or "tests" or "test",
        "dotnet" or "rust" or "maven" or "gradle" => folder is "src" or "tests" or "test",
        _ => folder is "src" or "lib" or "app" or "tests" or "test" or "spec" or "e2e" or "__tests__",
    };

    /// <summary>When a .NET repository has no src/ or tests/ folder, the folders that hold a project file.</summary>
    private static void AddProjectFolders(FolderIndex index, string stackFolder, Action<string, string, Confidence> add)
    {
        var scope = stackFolder == "." ? string.Empty : stackFolder + "/";
        var projects = index.Files.Where(f => IsDotnetProject(f) && f.Path.StartsWith(scope, StringComparison.Ordinal) && f.Parent != stackFolder).Select(f => f.Parent).Distinct().ToList();
        foreach (var folder in projects.Where(p => !projects.Any(o => o != p && p.StartsWith(o + "/", StringComparison.Ordinal))))
        {
            var top = folder[scope.Length..].Split('/')[0];
            if (top is "src" or "tests" or "test")
            {
                continue;
            }

            add($"{folder}/**", $"Folder with a project file ({folder}/)", Confidence.Medium);
        }
    }

    private static StackCommands For(FolderIndex index, DetectedStack stack, List<string> warnings) => stack.Kind switch
    {
        "dotnet" => Dotnet(index, stack.Path),
        "node" => Node(index, stack.Path),
        "python" => Python(index, stack.Path, warnings),
        "go" => Simple(stack, "go.mod", d => d == "." ? "go build ./..." : $"go -C {d} build ./...", d => d == "." ? "go test ./..." : $"go -C {d} test ./..."),
        "rust" => Simple(stack, "Cargo.toml", d => d == "." ? "cargo build" : $"cargo build --manifest-path {d}/Cargo.toml", d => d == "." ? "cargo test" : $"cargo test --manifest-path {d}/Cargo.toml"),
        "maven" => Simple(stack, "pom.xml", d => d == "." ? "mvn -B -DskipTests package" : $"mvn -B -f {d}/pom.xml -DskipTests package", d => d == "." ? "mvn -B test" : $"mvn -B -f {d}/pom.xml test", Confidence.Medium),
        "gradle" => Simple(stack, "the Gradle build file", d => d == "." ? "gradle build -x test" : $"gradle -p {d} build -x test", d => d == "." ? "gradle test" : $"gradle -p {d} test", Confidence.Medium),
        _ => new StackCommands(null, null),
    };

    private static StackCommands Simple(DetectedStack stack, string file, Func<string, string> build, Func<string, string> test, Confidence confidence = Confidence.High)
    {
        var evidence = $"{file} in {Display(stack.Path)} (standard {stack.Kind} commands)";
        return new StackCommands(new Detected(build(stack.Path), evidence, confidence), new Detected(test(stack.Path), evidence, confidence));
    }

    private static StackCommands Dotnet(FolderIndex index, string d)
    {
        var solutions = index.FilesIn(d, f => f.HasExtension(".sln") || f.HasExtension(".slnx")).OrderBy(f => f.HasExtension(".slnx") ? 0 : 1).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
        if (solutions.Count > 0)
        {
            var folderName = d == "." ? System.IO.Path.GetFileName(index.Root.TrimEnd('\\', '/')) : d[(d.LastIndexOf('/') + 1)..];
            var chosen = solutions.FirstOrDefault(s => System.IO.Path.GetFileNameWithoutExtension(s.Name).Equals(folderName, StringComparison.OrdinalIgnoreCase)) ?? solutions[0];
            var confidence = solutions.Count == 1 ? Confidence.High : Confidence.Medium;
            var evidence = solutions.Count == 1
                ? $"Solution file {chosen.Path}"
                : $"Solution file {chosen.Path}, picked from {solutions.Count} solution files ({string.Join(", ", solutions.Select(s => s.Name))})";
            return new StackCommands(new Detected($"dotnet build \"{chosen.Path}\"", evidence, confidence), new Detected($"dotnet test \"{chosen.Path}\"", evidence, confidence));
        }

        var scope = d == "." ? string.Empty : d + "/";
        var projects = index.Files.Where(f => IsDotnetProject(f) && f.Path.StartsWith(scope, StringComparison.Ordinal)).OrderBy(f => f.Path, StringComparer.Ordinal).ToList();
        var tests = projects.Where(IsTestProject).ToList();
        var sources = projects.Except(tests).ToList();
        var build = sources.Count > 0 ? new Detected($"dotnet build \"{sources[0].Path}\"", $"Project file {sources[0].Path} (there is no solution file)", sources.Count == 1 ? Confidence.Medium : Confidence.Low) : null;
        var test = tests.Count > 0 ? new Detected($"dotnet test \"{tests[0].Path}\"", $"Test project {tests[0].Path} (there is no solution file)", tests.Count == 1 ? Confidence.Medium : Confidence.Low) : null;
        return new StackCommands(build, test);
    }

    private static StackCommands Node(FolderIndex index, string d)
    {
        var node = NodeProject.Read(index, d);
        if (node is null)
        {
            return new StackCommands(null, null);
        }

        var manifest = Rel(d, "package.json");
        var install = node.Install(index);
        var installWhy = $"{node.Manager} ({node.ManagerEvidence}) installs the dependencies first because a clean checkout has none";

        // One target: the root script, or the workspace tool's run over every project when the script only forwards
        // one target to the tool without a project name (it would build the default project only).
        Detected? Target(string target, Func<string, string> runScript)
        {
            var script = node.Script(target);
            var forwards = script is not null && node.ForwardsWithoutProject(script, target);
            var toolRun = node.ToolRun(target);
            var affected = node.ToolRun(target, affected: true);
            if (script is not null && !forwards)
            {
                var alternatives = toolRun is null ? null : new List<string> { toolRun, affected! };
                return new Detected(runScript(target), $"{manifest} defines the \"{target}\" script" + (node.Tool is null ? string.Empty : $"; {node.Tool} workspace"), Confidence.High, alternatives);
            }

            if (toolRun is null)
            {
                return null;
            }

            var pre = node.Script("pre" + target) is not null ? runScript("pre" + target) + " && " : string.Empty;
            var why = forwards
                ? $"{manifest} \"{target}\" script (\"{script}\") hands the target to {node.Tool} without a project name, which runs one project only; every project's {target} target runs instead"
                : $"{node.Tool} workspace ({node.Tool}.json) and no \"{target}\" script in {manifest}; every project's {target} target runs";
            if (pre.Length > 0)
            {
                why += $"; the \"pre{target}\" script runs first because it generates files";
            }

            var others = new List<string> { pre + affected };
            if (script is not null)
            {
                others.Add(runScript(target));
            }

            return new Detected(pre + toolRun, why, Confidence.Medium, others);
        }

        var buildTarget = Target("build", node.Run);
        var testTarget = node.Script("test") is { } testScript && testScript.Contains("no test specified", StringComparison.OrdinalIgnoreCase) ? null : Target("test", t => t == "test" ? node.RunTest() : node.Run(t));

        // Lint, type check and format check: run after the build, in the same command, as a pull request check does.
        var checks = new List<Detected>();
        foreach (var (kind, names) in NodeProject.CheckScripts)
        {
            var name = names.FirstOrDefault(n => node.Script(n) is not null);
            if (name is not null)
            {
                var script = node.Script(name)!;
                var command = node.ForwardsWithoutProject(script, name) && node.ToolRun(name) is { } all ? all : node.Run(name);
                checks.Add(new Detected(command, $"{kind}: {manifest} defines the \"{name}\" script", Confidence.High));
            }
            else if (kind == "lint" && node.Tool == "nx" && index.Files.Any(f => f.Parent == d && (f.Name.StartsWith("eslint.config.", StringComparison.OrdinalIgnoreCase) || f.Name.StartsWith(".eslintrc", StringComparison.OrdinalIgnoreCase))))
            {
                checks.Add(new Detected(node.ToolRun("lint")!, $"lint: nx workspace with an ESLint configuration in {Display(d)}", Confidence.Medium));
            }
        }

        Detected? build = null;
        if (buildTarget is not null)
        {
            var value = string.Join(" && ", new[] { install, buildTarget.Value }.Concat(checks.Select(c => c.Value)));
            var evidence = $"{buildTarget.Evidence}; {installWhy}" + (checks.Count == 0 ? string.Empty : $"; then {string.Join(", ", checks.Select(c => c.Evidence))}");
            build = buildTarget with { Value = value, Evidence = evidence, Alternatives = buildTarget.Alternatives?.Select(a => $"{install} && {a}").ToList() };
        }

        Detected? test = null;
        if (testTarget is not null)
        {
            // The gate runs the test command right after the build in the same checkout, so the install is done once.
            test = build is not null
                ? testTarget with { Evidence = testTarget.Evidence + "; the build command installs the dependencies first, in the same checkout" }
                : testTarget with { Value = $"{install} && {testTarget.Value}", Evidence = $"{testTarget.Evidence}; {installWhy}" };
        }

        return new StackCommands(build, test, checks);
    }

    /// <summary>
    /// The setup command that prepares a clean checkout: Python with requirements or pyproject gets a venv plus pip
    /// install, Node with a lock file gets the frozen install, .NET (restore is part of build) and the rest get none.
    /// </summary>
    public static Detected? Setup(FolderIndex index, IReadOnlyList<DetectedStack> stacks)
    {
        foreach (var stack in stacks)
        {
            var d = stack.Path;
            if (stack.Kind == "node" && NodeProject.Read(index, d) is { } node && node.HasLock(index))
            {
                return new Detected(node.Install(index), $"{node.Manager} lock file in {Display(d)}: a clean checkout has no installed packages", Confidence.High);
            }

            if (stack.Kind == "python")
            {
                var cd = d == "." ? string.Empty : $"cd {d} && ";
                var inside = VenvPython(".");
                var requirements = Rel(d, "requirements.txt");
                if (index.FileExists(requirements))
                {
                    return new Detected($"{cd}python -m venv .venv && {inside} -m pip install -r requirements.txt", $"{requirements} lists the dependencies; a clean checkout has no virtual environment. The proposed build and test commands run with {VenvPython(d)}", Confidence.Medium);
                }

                var pyproject = Rel(d, "pyproject.toml");
                if (index.FileExists(pyproject))
                {
                    return new Detected($"{cd}python -m venv .venv && {inside} -m pip install -e .[test]", $"{pyproject} defines the project; a clean checkout has no virtual environment. Adjust the extra ([test]) to the project. The proposed build and test commands run with {VenvPython(d)}", Confidence.Medium);
                }
            }
        }

        return null;
    }

    /// <summary>The interpreter of the virtual environment the setup creates in folder <paramref name="d"/>: <c>.venv/bin</c>, or <c>.venv\Scripts</c> on Windows.</summary>
    internal static string VenvPython(string d, bool? windows = null)
    {
        var win = windows ?? OperatingSystem.IsWindows();
        var folder = d == "." ? string.Empty : d + "/";
        var path = folder + (win ? ".venv/Scripts/python" : ".venv/bin/python");
        return win ? path.Replace('/', '\\') : path;
    }

    private static StackCommands Python(FolderIndex index, string d, List<string> warnings)
    {
        var scope = d == "." ? string.Empty : d + "/";
        var inScope = index.Files.Where(f => f.Path.StartsWith(scope, StringComparison.Ordinal)).ToList();
        var pytestEvidence = PytestEvidence(index, d, inScope, out var strong);
        var testFiles = inScope.Where(f => f.HasExtension(".py") && (f.Name.StartsWith("test_", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase))).ToList();
        var unittestFile = testFiles.FirstOrDefault(f => Regex.IsMatch(index.Read(f.Path, 20_000), @"^\s*(import unittest|from unittest\b)", RegexOptions.Multiline));
        var hasTests = testFiles.Count > 0 || TestFolders.Any(t => index.DirectoryExists(Rel(d, t)));
        var target = d == "." ? string.Empty : " " + d;
        // When a setup command is proposed it creates .venv, so the commands must use that interpreter.
        var py = index.FileExists(Rel(d, "requirements.txt")) || index.FileExists(Rel(d, "pyproject.toml")) ? VenvPython(d) : "python";
        var pytestCommand = $"{py} -m pytest{target}";
        var unittestCommand = $"{py} -m unittest discover{(d == "." ? string.Empty : " -s " + d)}";
        var others = new List<string>();
        if (index.FileExists(Rel(d, "uv.lock")))
        {
            others.Add($"{PythonHints.UvTest} (uv.lock exists)");
        }

        if (index.FileExists(Rel(d, "tox.ini")))
        {
            others.Add("tox (tox.ini exists)");
        }

        if (index.FileExists(Rel(d, "noxfile.py")))
        {
            others.Add("nox (noxfile.py exists)");
        }

        if (index.FileExists(Rel(d, "Makefile")) && Regex.IsMatch(index.Read(Rel(d, "Makefile")), @"^test\s*:", RegexOptions.Multiline))
        {
            others.Add("make test (Makefile has a test target)");
        }

        foreach (var script in new[] { "scripts/test", "scripts/test.sh" })
        {
            if (index.FileExists(Rel(d, script)))
            {
                others.Add($"{script} ({script} exists)");
                break;
            }
        }

        Detected? test;
        if (pytestEvidence is not null && strong)
        {
            test = new Detected(pytestCommand, pytestEvidence, Confidence.High, others.Count > 0 ? others : null);
        }
        else if (unittestFile is not null)
        {
            var alt = pytestEvidence is null ? others : [.. others, $"{pytestCommand} ({pytestEvidence}, but nothing shows it is the test runner)"];
            test = new Detected(unittestCommand, $"{unittestFile.Path} imports unittest", Confidence.Medium, alt.Count > 0 ? alt : null);
        }
        else if (pytestEvidence is not null)
        {
            test = new Detected(pytestCommand, $"{pytestEvidence}, but nothing shows it is the test runner (no pytest section, no test files, no dependency entry). Confirm before relying on it", Confidence.Low, others.Count > 0 ? others : null);
        }
        else if (hasTests)
        {
            test = new Detected(unittestCommand, $"A test folder exists in {Display(d)} but nothing says which runner; unittest is the standard one", Confidence.Low, others.Count > 0 ? others : null);
        }
        else
        {
            test = null;
            warnings.Add($"Python: no tests found in {Display(d)}. The test command can stay empty on purpose; the gate's \"requires a test change\" rule then has nothing to run against.");
        }

        var source = index.DirectoryExists(Rel(d, "src")) ? Rel(d, "src") : d;
        var build = new Detected($"{py} -m compileall -q {source}","Python has no build step; this only checks that the code compiles. Replace it if the project has a real one", Confidence.Low);
        warnings.Add("Python: the build and test commands run on a clean checkout, so the dependencies must already be installed for the interpreter that runs them (a virtual environment on PATH, or an install step in the command).");
        return new StackCommands(build, test);
    }

    /// <summary>
    /// Why pytest looks like the test runner, or null when nothing mentions it. <paramref name="strong"/> is true only for real
    /// evidence: a pytest section or file, or pytest in the declared dependencies together with pytest-style test files.
    /// A bare mention (a comment, a lint config) returns a description with <paramref name="strong"/> false.
    /// </summary>
    private static string? PytestEvidence(FolderIndex index, string d, List<IndexEntry> inScope, out bool strong)
    {
        strong = true;
        foreach (var name in new[] { "pytest.ini", "conftest.py" })
        {
            if (index.FileExists(Rel(d, name)))
            {
                return $"{Rel(d, name)} exists";
            }
        }

        var sections = new (string File, string Pattern)[]
        {
            ("pyproject.toml", @"^\s*\[tool\.pytest[^\]]*\]"),
            ("setup.cfg", @"^\s*\[(tool:pytest|pytest)\]"),
            ("tox.ini", @"^\s*\[pytest\]"),
        };
        foreach (var (file, pattern) in sections)
        {
            var path = Rel(d, file);
            if (!index.FileExists(path))
            {
                continue;
            }

            var match = Regex.Match(index.Read(path), pattern, RegexOptions.Multiline);
            if (match.Success)
            {
                return $"{path} has a {match.Value.Trim()} section";
            }
        }

        var hasTestFiles = inScope.Any(f => f.HasExtension(".py") && (f.Name.StartsWith("test_", StringComparison.OrdinalIgnoreCase) || f.Name.EndsWith("_test.py", StringComparison.OrdinalIgnoreCase)));
        var requirement = inScope.FirstOrDefault(f => IsRequirements(f) && Regex.IsMatch(index.Read(f.Path), @"^\s*pytest\s*($|[<>=!~\[;#])", RegexOptions.Multiline | RegexOptions.IgnoreCase));
        var declared = requirement is not null ? $"{requirement.Path} lists pytest" : null;
        if (declared is null && index.FileExists(Rel(d, "pyproject.toml")) && Regex.IsMatch(index.Read(Rel(d, "pyproject.toml")), @"[""']pytest\s*(\[[^\]""']*\])?\s*([<>=!~][^""']*)?[""']", RegexOptions.IgnoreCase))
        {
            declared = $"{Rel(d, "pyproject.toml")} lists pytest as a dependency";
        }

        if (declared is not null && hasTestFiles)
        {
            return declared;
        }

        strong = false;
        if (declared is not null)
        {
            return declared;
        }

        foreach (var name in new[] { "pyproject.toml", "setup.cfg", "tox.ini" })
        {
            var path = Rel(d, name);
            if (index.FileExists(path) && index.Read(path).Contains("pytest", StringComparison.OrdinalIgnoreCase))
            {
                return $"{path} mentions pytest";
            }
        }

        return null;
    }

    private static void AddTopmost(List<DetectedStack> stacks, string kind, List<IndexEntry> files)
    {
        var folders = files.GroupBy(f => f.Parent).OrderBy(g => g.Key == "." ? 0 : g.Key.Count(c => c == '/') + 1).ThenBy(g => g.Key, StringComparer.Ordinal);
        var kept = new List<string>();
        foreach (var group in folders)
        {
            if (kept.Any(k => k == "." || group.Key.StartsWith(k + "/", StringComparison.Ordinal)))
            {
                continue;
            }

            kept.Add(group.Key);
            stacks.Add(new DetectedStack(kind, group.Key, string.Join(", ", group.Select(f => f.Name).Distinct().Take(4))));
        }
    }

    private static bool IsDotnetProject(IndexEntry f) => f.HasExtension(".csproj") || f.HasExtension(".fsproj");

    private static bool IsRequirements(IndexEntry f) => f.Name.StartsWith("requirements", StringComparison.OrdinalIgnoreCase) && f.HasExtension(".txt");

    private static bool IsTestProject(IndexEntry f)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(f.Name);
        return name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Test", StringComparison.OrdinalIgnoreCase)
            || f.Path.Split('/').Any(s => s.Equals("tests", StringComparison.OrdinalIgnoreCase) || s.Equals("test", StringComparison.OrdinalIgnoreCase));
    }

    private static string ParentFolder(string path) => path.Contains('/', StringComparison.Ordinal) ? path[..path.LastIndexOf('/')] : ".";

    private static string Rel(string folder, string name) => folder == "." ? name : folder + "/" + name;

    private static string Display(string folder) => folder == "." ? "the top folder" : folder + "/";
}
