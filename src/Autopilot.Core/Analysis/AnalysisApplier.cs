using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Analysis;

/// <summary>Turns an analysis into project settings, and into text that says what was chosen and why.</summary>
public static class AnalysisApplier
{
    /// <summary>
    /// The settings an analysis suggests, a complete starting point that a person can still edit. Detected context
    /// documents are not added: their text is instructions from the repository, so the context list stays empty until
    /// a person selects files.
    /// </summary>
    public static AutopilotConfig ToConfig(ProjectAnalysis analysis, AutopilotConfig? start = null)
    {
        var config = start ?? new AutopilotConfig();
        config = config with
        {
            BaseBranch = analysis.BaseBranch.Value,
            Commands = new CommandsConfig
            {
                Build = analysis.Build?.Value ?? config.Commands.Build,
                Test = analysis.Test?.Value ?? config.Commands.Test,
                Setup = analysis.Setup?.Value ?? config.Commands.Setup,
            },
            WritablePaths = [.. analysis.WritablePaths.Select(p => p.Value)],
            RiskPaths = [.. analysis.RiskPaths.Select(p => p.Value)],
            Context = [],
        };

        if (!string.IsNullOrWhiteSpace(analysis.Remote) && analysis.Remote != "origin")
        {
            config = config with { RemoteSetting = analysis.Remote };
        }

        if (analysis.AgentCommands.Count > 0)
        {
            // The red-test role writes and runs tests like the implementer, and the reviewer runs the build and the tests: all three
            // get the commands of the detected stack, never the built-in .NET list (ADR 0150).
            var commands = analysis.AgentCommands.Select(c => c.Value).ToList();
            var reviewer = commands.Where(c => !c.StartsWith("git ", StringComparison.Ordinal)).Concat(["git diff", "git log", "git show", "git status"]).ToList();
            config = config with
            {
                Roles = config.Roles with
                {
                    Implementer = config.Roles.Implementer with { AllowedCommands = commands },
                    RedTest = config.Roles.RedTest with { AllowedCommands = commands },
                    Reviewer = config.Roles.Reviewer with { AllowedCommands = reviewer },
                },
            };
        }

        // The built-in spec.uiPaths are Autopilot's own folders. A project with a recognised stack that is not .NET gets the
        // UI files of that stack; the others get none, so the Spec step goes by the words alone.
        if (analysis.Stacks.Count > 0 && analysis.Stacks.All(s => s.Kind != "dotnet"))
        {
            config = config with
            {
                Spec = config.Spec with
                {
                    UiPaths = analysis.Stacks.Any(s => s.Kind == "node") ? ["**/*.html", "**/*.css", "**/*.scss", "**/*.tsx", "**/*.jsx", "**/*.vue"] : [],
                },
            };
        }

        if (analysis.TestPaths.Count > 0)
        {
            config = config with { Gate = config.Gate with { TestPaths = [.. analysis.TestPaths.Select(p => p.Value)] } };
        }

        if (analysis.TaskSource.Value == ProjectRegistry.AzureDevOpsSource && analysis.AzureDevOps is { } ado)
        {
            var settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["organizationUrl"] = ado.OrganizationUrl.Value,
                ["project"] = ado.Project.Value,
                ["repository"] = ado.Repository.Value,
                ["auth"] = "pat",
            };
            config = config with
            {
                Modules = config.Modules with
                {
                    WorkItems = new ModuleConfig { Type = ProjectRegistry.AzureDevOpsSource, Settings = settings },
                    Publisher = new ModuleConfig { Type = ProjectRegistry.AzureDevOpsSource, Settings = settings },
                },
            };
        }

        return config;
    }

    /// <summary>A readable report: each value, how sure the analyzer is, and the evidence.</summary>
    public static string Describe(ProjectAnalysis a)
    {
        var text = new StringBuilder();
        void Line(string label, Detected? d)
        {
            text.Append("  ").Append(label.PadRight(14));
            if (d is null)
            {
                text.AppendLine("(not detected)");
                return;
            }

            text.Append(d.Value).Append("   [").Append(d.Confidence.ToString().ToLowerInvariant()).Append("] ").AppendLine(d.Evidence);
            if (d.Alternatives is { Count: > 0 })
            {
                text.Append(new string(' ', 16)).Append("other choices: ").AppendLine(string.Join("; ", d.Alternatives));
            }
        }

        text.AppendLine($"Folder: {a.Folder}");
        Line("Git root", a.GitRoot);
        text.AppendLine($"  Remotes       {(a.Remotes.Count == 0 ? "(none)" : string.Join("; ", a.Remotes.Select(r => $"{r.Name} = {r.Url} ({r.Kind})")))}");
        Line("Base branch", a.BaseBranch);
        Line("Read from", a.ReadFrom);
        text.AppendLine($"  Stacks        {(a.Stacks.Count == 0 ? "(none recognised)" : string.Join("; ", a.Stacks.Select(s => $"{s.Kind} in {s.Path} ({s.Evidence})")))}");
        Line("Build", a.Build);
        Line("Test", a.Test);
        if (a.Setup is not null)
        {
            Line("Setup", a.Setup);
        }
        foreach (var check in a.Checks)
        {
            Line("  in build", check);
        }
        Line("Task source", a.TaskSource);
        if (a.AzureDevOps is { } ado)
        {
            Line("Organisation", ado.OrganizationUrl);
            Line("Project", ado.Project);
            Line("Repository", ado.Repository);
        }

        Line("Key", a.Key);
        Line("Name", a.DisplayName);
        Group(text, "Writable paths", a.WritablePaths);
        Group(text, "Risk paths", a.RiskPaths);
        Group(text, "Agent commands", a.AgentCommands);
        Group(text, "Test files", a.TestPaths);
        Group(text, "Context (found, not selected: these are instructions from the repository; list the ones you want under \"context\")", [.. a.Context.Select(c => new Detected(c.Value, c.Evidence, c.Confidence))]);
        if (a.NeedsInput.Count > 0)
        {
            text.AppendLine("Needs a person:");
            foreach (var n in a.NeedsInput)
            {
                text.AppendLine($"  - {n.Question}");
            }
        }

        foreach (var w in a.Warnings)
        {
            text.AppendLine($"Note: {w}");
        }

        return text.ToString().TrimEnd();
    }

    private static void Group(StringBuilder text, string title, IReadOnlyList<Detected> items)
    {
        text.AppendLine($"{title}:");
        if (items.Count == 0)
        {
            text.AppendLine("  (none found)");
            return;
        }

        foreach (var d in items)
        {
            text.AppendLine($"  {d.Value}   [{d.Confidence.ToString().ToLowerInvariant()}] {d.Evidence}");
        }
    }
}
