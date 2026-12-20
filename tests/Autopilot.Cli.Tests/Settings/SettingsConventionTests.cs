using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests.Settings;

/// <summary>
/// Every stored setting acts or says it does not yet (ADR 0186). A setting acts when compiled code outside the settings records and
/// the config loader reads it. One that nothing reads carries <see cref="PlannedSettingAttribute"/>; the Settings page hides it.
/// </summary>
public sealed class SettingsConventionTests
{
    [Fact]
    public void Every_setting_is_read_by_behaviour_or_marked_planned()
    {
        var unread = SettingsInventory.All.Where(e => !e.IsPlanned && e.ReadBy.Count == 0).Select(e => e.Path).ToList();

        Assert.True(unread.Count == 0,
            "No code reads these settings. Give each behaviour, or mark its property [PlannedSetting(\"why\")] so the Settings page hides it (ADR 0186):"
            + Environment.NewLine + string.Join(Environment.NewLine, unread));
    }

    [Fact]
    public void A_planned_setting_is_read_by_nothing()
    {
        var read = SettingsInventory.All.Where(e => e.IsPlanned && e.ReadBy.Count > 0)
            .Select(e => $"{e.Path}: {string.Join(", ", e.ReadBy)}").ToList();

        Assert.True(read.Count == 0,
            "These settings are marked [PlannedSetting] but code reads them. Remove the mark (ADR 0186):"
            + Environment.NewLine + string.Join(Environment.NewLine, read));
    }

    [Fact]
    public void The_planned_paths_the_Settings_page_hides_are_the_marked_settings()
    {
        var marked = SettingsInventory.All.Where(e => e.IsPlanned).Select(e => e.Path).Order(StringComparer.Ordinal).ToList();

        Assert.NotEmpty(marked);
        Assert.Equal(marked, PlannedSettings.Paths.Order(StringComparer.Ordinal).ToList());
    }
}
