namespace Autopilot.Core.Onboarding;

/// <summary>Reads every style fact of a repository folder with the style readers. Read only: no model, no network, nothing written.</summary>
public static class StyleFactsReader
{
    /// <summary>
    /// The facts of the editor config, the lint and format configs, the naming habits, the test habits and the type checks.
    /// A reader that fails on an unreadable file is skipped; a missing folder gives no facts.
    /// </summary>
    public static IReadOnlyList<StyleFact> ReadAll(string repoRoot)
    {
        var facts = new List<StyleFact>();
        if (!Directory.Exists(repoRoot))
        {
            return facts;
        }

        foreach (var read in new Func<string, IReadOnlyList<StyleFact>>[]
        {
            StyleEditorConfig.ReadFacts, StyleLintConfigs.ReadFacts, StyleNaming.ReadFacts, StyleTestHabits.ReadFacts, StyleTypeChecks.ReadFacts,
        })
        {
            try
            {
                facts.AddRange(read(repoRoot));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // One unreadable source gives no facts; the other readers still run.
            }
        }

        return facts;
    }
}
