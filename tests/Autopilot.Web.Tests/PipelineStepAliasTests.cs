using System.Text.RegularExpressions;
using Autopilot.Core;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 635, ADR 0095: data stored with an old stage name shows under the new step, and the scripts keep no list of the
/// step names. Old names appear here on purpose.
/// </summary>
public sealed class PipelineStepAliasTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static AgentRunRecord Run(string role) =>
        new(1, "7", "pool-1", role, null, 1, T0, T0.AddMinutes(2), true, TokenUsage.Zero, 0m, null, null);

    [Theory]
    [InlineData("Qualify", "Triage")]
    [InlineData("Implement", "Build")]
    [InlineData("Verify dev", "Verify")]
    [InlineData("Verify prod", "Verify")]
    public void A_run_stored_with_an_old_stage_name_is_logged_under_the_new_step(string stored, string step)
    {
        Assert.Equal(step, Assert.Single(PipelineRunView.LogOf([Run(stored)])).Stage);
    }

    [Theory]
    [InlineData("Implement", "Build")]
    public void A_run_stored_with_an_old_stage_name_has_its_chip_under_the_new_step(string stored, string step)
    {
        var stages = PipelineRunView.StagesOf([Run(stored)], null);

        Assert.Contains(stages.Single(s => s.Step == step).SubSteps, c => c.Name == stored && c.State == DotState.Done);
    }

    [Theory]
    [InlineData("Qualify", "Triage", null)]
    [InlineData("Implement", "Build", "Code")]
    public void A_slot_stage_with_an_old_name_runs_under_the_new_step(string stored, string step, string? chip)
    {
        var slot = new PoolSlot("7", "running", "slot 1", T0, stored, 1, T0);

        var stage = PipelineRunView.StagesOf([], slot).Single(s => s.Step == step);

        Assert.Equal(DotState.Current, stage.State);
        Assert.Equal(chip is null, stage.SubSteps.Count == 0);
        Assert.True(chip is null || stage.SubSteps.Any(c => c.Name == chip && c.State == DotState.Current));
    }

    [Fact]
    public void The_scripts_read_an_old_slot_stage_and_an_old_saved_filter_as_the_new_step()
    {
        var r = PipelineLiveStepsTests.RunNode($$"""
            const { setStepRegistry } = await import('./stepnames.js');
            setStepRegistry({{WwwrootFiles.StepRegistryJson}});
            const pl = await import('./pipeline-list.js');
            const card = { dots: [{ step: 'Triage', id: 'intake', state: 'problem' }], labels: [] };
            const item = { id: 1, title: 't' };
            const pick = name => pl.matchesFilters(item, card, { step: [name] }, new Map());
            console.log(JSON.stringify({
              steps: ['Qualify', 'Implement', 'Verify dev', 'Verify prod'].map(s => pl.poolStep(s)[0]),
              filter: [pick('Qualify'), pick('Implement'), pick('Intake'), pick('intake'), pick('Triage')],
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Triage", "Build", "Verify", "Verify"], v.GetProperty("steps").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([true, false, true, true, true], v.GetProperty("filter").EnumerateArray().Select(x => x.GetBoolean()));
    }

    [Fact]
    public void The_scripts_ask_the_api_for_the_registry_without_doubling_the_api_prefix()
    {
        var r = PipelineLiveStepsTests.RunNode($$"""
            const { ensureStepRegistry, stepName } = await import('./stepnames.js');
            const asked = [];
            await ensureStepRegistry(async path => { asked.push(path); return {{WwwrootFiles.StepRegistryJson}}; });
            console.log(JSON.stringify({ asked, name: stepName('build') }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["/pipeline/steps"], v.GetProperty("asked").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Build", v.GetProperty("name").GetString());
    }

    [Fact]
    public void No_script_holds_a_literal_list_of_the_step_names()
    {
        var names = PipelineSteps.Steps.Concat(["Start", "Qualify", "Implement", "Verify dev", "Verify prod"]).ToHashSet(StringComparer.Ordinal);
        var folder = Path.GetDirectoryName(WwwrootFiles.FullPath("js/pipeline.js"))!;
        var found = new List<string>();
        foreach (var file in Directory.GetFiles(folder, "*.js"))
        {
            // Every innermost array literal: two or more step names in one is a copy of the registry.
            foreach (Match list in Regex.Matches(File.ReadAllText(file), @"\[[^\[\]]*\]"))
            {
                var held = Regex.Matches(list.Value, @"['""`]([^'""`\r\n]*)['""`]").Select(m => m.Groups[1].Value).Where(names.Contains).Distinct().ToList();
                if (held.Count > 1) found.Add($"{Path.GetFileName(file)}: {string.Join(", ", held)}");
            }
        }

        Assert.Empty(found);
    }
}
