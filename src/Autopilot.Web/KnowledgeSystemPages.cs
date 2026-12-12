using System.Globalization;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tools;

namespace Autopilot.Web;

/// <summary>
/// The generated pages of the System group on the Knowledge page. A page is built from the project's config and
/// files on every request and never stored, so it cannot go stale. Addresses start with <see cref="Prefix"/>.
/// </summary>
public static class KnowledgeSystemPages
{
    public const string Prefix = "system/";

    private sealed record Page(string Id, string Title, string Route, string SourceLabel, Func<ProjectScope, AutopilotConfig, string> Build);

    private static readonly Page[] Pages =
    [
        new("agent-roles", "Agent roles", "settings", "Settings: roles", AgentRoles),
        new("commands-and-paths", "Project commands and paths", "settings", "Settings: project", CommandsAndPaths),
        new("pipeline", "Pipeline", "settings", "Settings: pipeline", PipelineSteps),
        new("agent-context", "What the agents get", "knowledge", "Knowledge entries", AgentContext),
        new("integrations-and-tools", "Integrations and tools", "settings", "Settings: modules", IntegrationsAndTools),
    ];

    public static bool IsSystemPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.Replace('\\', '/').Trim().Trim('/').StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The entries of the System group for the tree.</summary>
    public static IReadOnlyList<object> TreeEntries() =>
        [.. Pages.Select(p => new { name = p.Id, path = Prefix + p.Id, type = "entry", kind = "system", title = p.Title, tags = new[] { "generated" }, children = Array.Empty<object>() })];

    /// <summary>One generated page in the shape of GET /kb/entry; throws <see cref="NotFoundException"/> for an unknown address.</summary>
    public static object Entry(ProjectScope scope, string path)
    {
        var id = path.Replace('\\', '/').Trim().Trim('/')[Prefix.Length..];
        var page = Pages.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new NotFoundException($"There is no knowledge entry '{path}'.");

        string markdown;
        try
        {
            markdown = page.Build(scope, ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder));
        }
        catch (ConfigException e)
        {
            markdown = $"The project settings cannot be read, so this page cannot be built.\n\n> {e.Message.ReplaceLineEndings(" ")}\n";
        }

        return new
        {
            Path = Prefix + page.Id,
            page.Title,
            Kind = "system",
            Tags = new[] { "generated" },
            Status = (string?)null,
            updated = (string?)null,
            reviewed = (string?)null,
            Sources = Array.Empty<string>(),
            Always = false,
            Roles = Array.Empty<string>(),
            HasFrontMatter = true,
            markdown,
            version = (string?)null,
            linksTo = Array.Empty<object>(),
            linkedFrom = Array.Empty<object>(),
            generated = true,
            source = new { label = page.SourceLabel, route = page.Route },
        };
    }

    private static string Cell(string? value) => (string.IsNullOrWhiteSpace(value) ? "-" : value).Replace("|", "\\|").ReplaceLineEndings(" ");

    private static string Code(IEnumerable<string>? values)
    {
        var list = (values ?? []).Select(v => "`" + v.Replace("`", "'") + "`").ToList();
        return list.Count == 0 ? "none" : string.Join(", ", list);
    }

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static readonly (string Name, AgentRole Role)[] Roles =
    [
        ("Triage", AgentRole.Triage), ("Implementer", AgentRole.Implementer), ("Reviewer", AgentRole.Reviewer),
    ];

    private static string AgentRoles(ProjectScope scope, AutopilotConfig config)
    {
        var sb = new StringBuilder();
        sb.AppendLine("The prompt, model, tools and limits each role runs with. Every prompt is the one built into Autopilot: a project has no prompt override.");
        sb.AppendLine();
        foreach (var (name, role) in Roles)
        {
            var r = config.Roles.For(role);
            AppendRole(sb, name, PromptLibrary.SystemPrompt(role), r.Model ?? config.Model, r, role);
        }

        var master = config.Pool.Master;
        sb.AppendLine("## Pool master");
        sb.AppendLine();
        sb.AppendLine("Answers questions and classifies failures while the pool runs without a person. It only reads: Read, Grep, Glob, no shell.");
        sb.AppendLine();
        sb.AppendLine($"- Enabled: {(master.Enabled ? "yes" : "no")}");
        sb.AppendLine($"- Model: {Cell(master.Model ?? config.Pool.Model ?? config.Model ?? "default of Claude Code")}");
        sb.AppendLine($"- Decisions in any {Num(master.DecisionWindowHours)} hours: {Num(master.DecisionLimit)}");
        sb.AppendLine($"- Categories that stay with a person: {Code(master.StayHuman)}");
        sb.AppendLine();
        return sb.ToString();
    }

    private static void AppendRole(StringBuilder sb, string name, string prompt, string? model, RoleConfig r, AgentRole role)
    {
        sb.AppendLine($"## {name}");
        sb.AppendLine();
        sb.AppendLine($"- Prompt: built-in default, {Num(prompt.Length)} characters (about {Num(KbIndex.EstimateTokens(prompt))} tokens)");
        sb.AppendLine($"- Model: {Cell(model ?? "default of Claude Code")}");
        sb.AppendLine($"- Tools: {Code(r.AllowedTools)}");
        sb.AppendLine($"- Allowed commands: {Code(r.AllowedCommands)}");
        sb.AppendLine($"- Tool-call limit: {Num(r.MaxToolCalls)}" + (r.CanChangeFiles ? $", stops after {Num(r.StallCalls)} calls without progress" : ""));
        sb.AppendLine($"- Time limit: {Num((int)r.TimeoutFor(role).TotalMinutes)} minutes");
        sb.AppendLine();
    }

    private static string CommandsAndPaths(ProjectScope scope, AutopilotConfig config)
    {
        var g = config.Gate;
        var sb = new StringBuilder();
        sb.AppendLine("## Commands");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(config.Commands.Setup)) sb.AppendLine($"- Setup: `{config.Commands.Setup}`");
        sb.AppendLine($"- Build: `{config.Commands.Build}`");
        sb.AppendLine($"- Test: `{config.Commands.Test}`");
        sb.AppendLine();
        sb.AppendLine("## Paths");
        sb.AppendLine();
        sb.AppendLine($"- Writable paths: {Code(config.WritablePaths)}");
        sb.AppendLine($"- Risk paths: {Code(config.RiskPaths)}");
        sb.AppendLine($"- Base branch: `{config.BaseBranch}`");
        sb.AppendLine();
        sb.AppendLine("## Gate");
        sb.AppendLine();
        sb.AppendLine($"- Files changed outside tests: at most {Num(g.MaxFilesChanged)}");
        sb.AppendLine($"- Source lines changed: at most {Num(g.MaxSourceLinesChanged)}");
        sb.AppendLine($"- A test must change with the code: {(g.RequireTestChange ? "yes" : "no")}");
        sb.AppendLine($"- Tests run: {g.Scope}");
        sb.AppendLine();
        sb.AppendLine("## Pool");
        sb.AppendLine();
        sb.AppendLine($"- Overlap mode: {config.Pool.Overlap}");
        sb.AppendLine($"- Serial paths: {Code(config.Pool.SerialPaths)}");
        sb.AppendLine($"- Agents at once: {Num(config.Pool.Concurrency)}");
        sb.AppendLine();
        sb.AppendLine("## Merge and trust");
        sb.AppendLine();
        sb.AppendLine($"- Merge mode: {config.Merge.By}");
        sb.AppendLine($"- Trust level: {config.Trust}");
        sb.AppendLine();
        return sb.ToString();
    }

    private static string PipelineSteps(ProjectScope scope, AutopilotConfig config)
    {
        var definition = PipelineRegistry.Resolve(config);
        var sb = new StringBuilder();
        sb.AppendLine($"The pipeline in use is **{definition.Name}** (`{definition.Id}`). {definition.Description}");
        sb.AppendLine();
        sb.AppendLine("| Stage | Step | What it may change |");
        sb.AppendLine("|---|---|---|");
        foreach (var stage in definition.Stages)
        {
            foreach (var step in stage.Steps)
            {
                sb.AppendLine($"| {Cell(PipelineDisplaySteps.NameFor(step.Id) ?? PipelineDisplaySteps.NameFor(stage.Id) ?? stage.Name)} | {Cell(step.Name)} | {Cell(MayChange(step.Id, config))} |");
            }
        }

        sb.AppendLine();
        return sb.ToString();
    }

    private static string MayChange(string stepId, AutopilotConfig config) => stepId switch
    {
        "triage" => "Nothing in the repository. Reads files and gives a verdict.",
        "spec" => "One mockup file of the task.",
        "code" or "fix" => "Files in the writable paths: " + string.Join(", ", config.WritablePaths) + ".",
        "red-test" => "Test files only: " + string.Join(", ", config.Gate.TestPaths) + ".",
        "goal-check" => "Nothing. Runs the task's stored check command, when the task has one and the shell policy allows it.",
        "green-test" => "Nothing. Runs the tests.",
        var s when s.StartsWith("review", StringComparison.Ordinal) => "Nothing. Reads the change and lists findings.",
        "approve" => "Nothing. Builds, runs the tests and checks the size limits.",
        "draft-pr" => "Pushes the branch and opens a draft pull request.",
        "pool-branch" => "Pushes the branch and opens a draft pull request; the pool then merges it into the pool branch.",
        "recheck" => "Nothing. The pool builds and tests the merge result and undoes a merge that fails.",
        _ => "-",
    };

    private static string AgentContext(ProjectScope scope, AutopilotConfig config)
    {
        var tree = KnowledgeScanner.Scan(scope.Project.RepositoryFolder);
        var entries = tree.Entries.Where(e => e.IsValid).ToList();
        // The workspace home folder (ADR 0129) comes after the project's entries; a project entry at the same path wins; "home": false leaves it out.
        var home = HomeKnowledge.Resolve(config) ? HomeKnowledge.Load(true, KnowledgeHomePages.Folder(scope)) : HomeKnowledgeResult.None;
        entries.AddRange(HomeKnowledge.Overlay(entries, home.Entries.Where(e => e.IsValid)));
        var sb = new StringBuilder();
        sb.AppendLine("What each role receives before it starts, from the knowledge entries and the project's rule files. Sizes are estimated tokens (4 characters each); entries are placed in this order until the budget of "
            + Num(KbContextAssembler.DefaultTokenBudget) + " tokens is full. A search by task text adds more entries at run time; those are not listed here.");
        sb.AppendLine();
        if (!HomeKnowledge.Resolve(config))
        {
            sb.AppendLine("The workspace home folder is left out: this project's settings say `\"home\": false`.");
        }
        else if (home.Warning is not null)
        {
            sb.AppendLine($"The workspace home folder could not be read, so it adds nothing: {Cell(home.Warning)}");
        }
        else if (home.Entries.Count > 0)
        {
            sb.AppendLine($"Entries from the workspace home folder `{KnowledgeHomePages.Folder(scope)}` (content hash `{home.Hash}`) come after the project's; they are the ones whose path starts with `{HomeKnowledge.PathPrefix}`. The source column says where each entry comes from.");
        }
        else
        {
            sb.AppendLine("The workspace home folder has no entries.");
        }

        sb.AppendLine();
        var skill = ProjectSkill.Block(ProjectSkill.Read(scope.Project.RepositoryFolder, scope.DataFolder)?.Text);
        var skillTokens = skill.Length == 0 ? 0 : KbIndex.EstimateTokens(skill);
        sb.AppendLine(skill.Length == 0
            ? "The project has no project skill yet. Once it is written, every agent gets it in its system prompt."
            : $"Every agent of the project, these roles and all others, also gets the project skill in its system prompt ({Num(skillTokens)} tokens, outside the budget).");
        sb.AppendLine();
        foreach (var (name, role) in Roles)
        {
            var roleName = name.ToLowerInvariant();
            var chosen = KbContextAssembler.Assemble(entries, string.Empty, roleName, string.Empty);
            sb.AppendLine($"## {name}");
            sb.AppendLine();
            sb.AppendLine("| Source | Tokens |");
            sb.AppendLine("|---|---|");
            sb.AppendLine($"| System prompt (built in) | {Num(KbIndex.EstimateTokens(PromptLibrary.SystemPrompt(role)))} |");
            if (skillTokens > 0) sb.AppendLine($"| Project skill | {Num(skillTokens)} |");
            foreach (var item in chosen.Items)
                sb.AppendLine($"| {Cell(item.Entry.Title)} (`{item.Entry.Path}`){(HomeKnowledge.IsHome(item.Entry) ? " - workspace home folder" : string.Empty)} | {Num(item.Tokens)} |");
            foreach (var path in config.Context) sb.AppendLine($"| Rule file `{path}` | {Num(FileTokens(scope.Project.RepositoryFolder, path))} |");
            sb.AppendLine($"| **Total entries and prompt** | **{Num(chosen.TotalTokens + skillTokens + KbIndex.EstimateTokens(PromptLibrary.SystemPrompt(role)))}** |");
            sb.AppendLine();
            var skills = KbContextAssembler.Skills(entries, roleName);
            sb.AppendLine($"Skills it can load by name: {(skills.Count == 0 ? "none" : string.Join(", ", skills.Select(s => Cell(s.Title))))}.");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    // The size of a rule file or of every .md file under a rule folder, in estimated tokens; 0 when it is missing.
    private static int FileTokens(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, ContextPaths.Normalize(relative)));
        if (!full.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)) return 0;
        try
        {
            if (File.Exists(full)) return KbIndex.EstimateTokens(File.ReadAllText(full));
            if (Directory.Exists(full)) return Directory.EnumerateFiles(full, "*.md", SearchOption.AllDirectories).Sum(f => KbIndex.EstimateTokens(File.ReadAllText(f)));
        }
        catch (IOException)
        {
            return 0;
        }

        return 0;
    }

    private static string IntegrationsAndTools(ProjectScope scope, AutopilotConfig config)
    {
        var m = config.Modules;
        var sb = new StringBuilder();
        sb.AppendLine("## Integrations");
        sb.AppendLine();
        sb.AppendLine($"- Work item source: {Module(m.WorkItems)}");
        sb.AppendLine($"- Publisher: {Module(m.Publisher)}");
        sb.AppendLine($"- Diagnostics: {Module(m.Diagnostics)}");
        sb.AppendLine($"- GitHub issue intake: {(config.Intake.Github.Enabled ? "on" : "off")}");
        sb.AppendLine($"- Repository agent assets: {config.RepoAssets}");
        sb.AppendLine($"- Knowledge storage: {config.Kb.Storage}");
        sb.AppendLine();
        sb.AppendLine("## Tools an agent may call");
        sb.AppendLine();
        sb.AppendLine("Claude Code tools by role: " + string.Join("; ", Roles.Select(r => $"{r.Name}: {Code(config.Roles.For(r.Role).AllowedTools)}")) + ".");
        sb.AppendLine();
        var registry = new ToolRegistry();
        registry.AddConnector(KbToolConnector.ForProject(scope.Project.RepositoryFolder, config, string.Empty, new KbProposalStore(scope.Workspace, scope.Project.Key), "0", scope.DataFolder));
        sb.AppendLine("| Knowledge tool | Kind | On | What it does |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var tool in registry.List())
        {
            sb.AppendLine($"| `{tool.Name}` | {tool.Tier.ToString().ToLowerInvariant()} | {(registry.IsEnabled(tool.Name) ? "yes" : "no")} | {Cell(tool.Description)} |");
        }

        sb.AppendLine();
        return sb.ToString();
    }

    private static string Module(ModuleConfig module) =>
        module.Settings.Count == 0 ? $"`{module.Type}`" : $"`{module.Type}` ({string.Join(", ", module.Settings.Keys.Order(StringComparer.Ordinal))})";
}
