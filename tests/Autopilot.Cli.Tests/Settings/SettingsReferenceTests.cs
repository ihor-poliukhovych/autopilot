namespace Autopilot.Cli.Tests.Settings;

/// <summary>docs/SETTINGS.md is generated from the settings records (ADR 0182). Set AUTOPILOT_UPDATE_DOCS=1 to write it.</summary>
public sealed class SettingsReferenceTests
{
    [Fact]
    public void The_settings_reference_matches_the_settings_records()
    {
        var path = Path.Combine(SettingsInventory.RepositoryRoot(), "docs", "SETTINGS.md");
        var expected = SettingsReference.Build();

        if (Environment.GetEnvironmentVariable("AUTOPILOT_UPDATE_DOCS") == "1")
        {
            File.WriteAllText(path, expected);
            return;
        }

        Assert.True(File.Exists(path), "docs/SETTINGS.md is missing. Generate it: AUTOPILOT_UPDATE_DOCS=1 dotnet test tests/Autopilot.Cli.Tests --filter SettingsReferenceTests");
        var actual = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.True(actual == expected,
            "docs/SETTINGS.md differs from the settings records. Regenerate it: AUTOPILOT_UPDATE_DOCS=1 dotnet test tests/Autopilot.Cli.Tests --filter SettingsReferenceTests");
    }
}
