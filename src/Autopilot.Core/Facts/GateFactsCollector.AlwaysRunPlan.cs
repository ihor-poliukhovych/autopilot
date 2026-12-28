using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

// The gate.alwaysRunTests entries of an affected plan (moved out of GateFactsCollector.cs to keep it under the file size limit).
public sealed partial class GateFactsCollector
{
    /// <summary>
    /// Adds the <c>gate.alwaysRunTests</c> entries to an affected plan. A project the change already picked keeps its whole run
    /// (the entry's filter does not narrow it); a new project runs with the entry's filter. Full and build-only plans are unchanged.
    /// </summary>
    private TestPlan WithAlwaysRun(TestPlan plan)
    {
        var entries = (config.Gate.AlwaysRunTests ?? []).Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Project)).ToList();
        if (entries.Count == 0 || !plan.IsAffected || plan.BuildOnly)
        {
            return plan;
        }

        var projects = plan.TestProjects.ToList();
        var filters = plan.TestFilters.ToDictionary(f => f.Key, f => f.Value, StringComparer.OrdinalIgnoreCase);
        var added = new List<string>();
        foreach (var entry in entries)
        {
            var project = entry.Project.Trim().Replace('\\', '/');
            if (projects.Contains(project, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            projects.Add(project);
            added.Add(string.IsNullOrWhiteSpace(entry.Filter) ? project : $"{project} (filter {entry.Filter!.Trim()})");
            if (!string.IsNullOrWhiteSpace(entry.Filter))
            {
                filters[project] = entry.Filter!.Trim();
            }
        }

        return plan with
        {
            TestProjects = projects,
            TestFilters = filters,
            Description = plan.Description + (added.Count > 0 ? $"; always-run tests (gate.alwaysRunTests): {string.Join(", ", added)}" : string.Empty),
        };
    }
}
