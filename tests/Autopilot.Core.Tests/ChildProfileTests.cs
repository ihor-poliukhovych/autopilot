using Autopilot.Core.Process;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0187: build, test and gate children get a per-run fake profile, never the person's profile folders.</summary>
public sealed class ChildProfileTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_parent))
        {
            Directory.Delete(_parent, recursive: true);
        }
    }

    private static Dictionary<string, string?> PersonalEnvironment() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["USERPROFILE"] = Path.Combine(Path.GetTempPath(), "fake-person"),
        ["HOME"] = Path.Combine(Path.GetTempPath(), "fake-person"),
        ["HOMEDRIVE"] = "C:",
        ["HOMEPATH"] = @"\Users\person",
        ["APPDATA"] = Path.Combine(Path.GetTempPath(), "fake-person", "AppData", "Roaming"),
        ["LOCALAPPDATA"] = Path.Combine(Path.GetTempPath(), "fake-person", "AppData", "Local"),
        ["XDG_CONFIG_HOME"] = Path.Combine(Path.GetTempPath(), "fake-person", ".config"),
        ["PATH"] = "x",
    };

    [Fact]
    public void The_profile_variables_point_into_a_new_folder_and_nothing_of_the_person_is_left()
    {
        var environment = PersonalEnvironment();

        using var profile = ChildProfile.Apply(environment, _parent);

        Assert.True(Directory.Exists(profile.Folder));
        Assert.StartsWith(_parent, profile.Folder, StringComparison.Ordinal);
        foreach (var name in ChildProfile.ProfileVariables)
        {
            Assert.StartsWith(profile.Folder, environment[name], StringComparison.Ordinal);
            Assert.DoesNotContain("fake-person", environment[name], StringComparison.Ordinal);
        }

        Assert.True(Directory.Exists(environment["APPDATA"]));
        Assert.True(Directory.Exists(environment["LOCALAPPDATA"]));
        Assert.False(environment.ContainsKey("HOMEDRIVE"));
        Assert.False(environment.ContainsKey("HOMEPATH"));
        Assert.False(environment.ContainsKey("XDG_CONFIG_HOME"));
        Assert.Equal("x", environment["PATH"]);
    }

    [Fact]
    public void The_package_cache_and_the_dotnet_home_stay_on_the_real_folders_so_a_restore_still_works()
    {
        var environment = PersonalEnvironment();
        var person = environment["USERPROFILE"]!;

        using var profile = ChildProfile.Apply(environment, _parent);

        Assert.Equal(Path.Combine(person, ".nuget", "packages"), environment["NUGET_PACKAGES"]);
        Assert.Equal(person, environment["DOTNET_CLI_HOME"]);
    }

    [Fact]
    public void A_package_cache_or_dotnet_home_the_environment_already_names_is_kept()
    {
        var environment = PersonalEnvironment();
        environment["NUGET_PACKAGES"] = "D:/cache/packages";
        environment["dotnet_cli_home"] = "D:/cache/dotnet";

        using var profile = ChildProfile.Apply(environment, _parent);

        Assert.Equal("D:/cache/packages", environment["NUGET_PACKAGES"]);
        Assert.Equal("D:/cache/dotnet", environment["dotnet_cli_home"]);
        Assert.DoesNotContain("DOTNET_CLI_HOME", environment.Keys.Where(k => k != "dotnet_cli_home"));
    }

    [Fact]
    public void An_nx_checkout_gets_its_own_workspace_data_folder_a_plain_one_none_and_a_set_value_is_kept()
    {
        var head = Path.Combine(_parent, "head");
        var baseDir = Path.Combine(_parent, "base");
        var plain = Path.Combine(_parent, "plain");
        foreach (var dir in new[] { head, baseDir, plain })
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(Path.Combine(head, "nx.json"), "{}");
        File.WriteAllText(Path.Combine(baseDir, "nx.json"), "{}");

        var headEnv = PersonalEnvironment();
        var baseEnv = PersonalEnvironment();
        var plainEnv = PersonalEnvironment();
        var setEnv = PersonalEnvironment();
        setEnv["nx_workspace_data_directory"] = "D:/mine";

        using var a = ChildProfile.Apply(headEnv, _parent, head);
        using var b = ChildProfile.Apply(baseEnv, _parent, baseDir);
        using var c = ChildProfile.Apply(plainEnv, _parent, plain);
        using var d = ChildProfile.Apply(setEnv, _parent, head);

        Assert.StartsWith(head, headEnv["NX_WORKSPACE_DATA_DIRECTORY"], StringComparison.Ordinal);
        Assert.StartsWith(baseDir, baseEnv["NX_WORKSPACE_DATA_DIRECTORY"], StringComparison.Ordinal);
        Assert.NotEqual(headEnv["NX_WORKSPACE_DATA_DIRECTORY"], baseEnv["NX_WORKSPACE_DATA_DIRECTORY"]);
        Assert.False(plainEnv.ContainsKey("NX_WORKSPACE_DATA_DIRECTORY"));
        Assert.Equal("D:/mine", setEnv["nx_workspace_data_directory"]);
    }

    [Fact]
    public void Each_run_gets_its_own_folder_and_dispose_deletes_it()
    {
        var first = ChildProfile.Apply(PersonalEnvironment(), _parent);
        var second = ChildProfile.Apply(PersonalEnvironment(), _parent);

        Assert.NotEqual(first.Folder, second.Folder);
        File.WriteAllText(Path.Combine(first.Folder, "AppData", "Local", "token.txt"), "x");
        first.Dispose();
        second.Dispose();

        Assert.False(Directory.Exists(first.Folder));
        Assert.False(Directory.Exists(second.Folder));
    }

    private static string EchoProfileCommand => OperatingSystem.IsWindows() ? "echo %USERPROFILE%" : "echo $HOME";

    private static string? RealProfile => Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");

    [Fact]
    public async Task A_shell_command_sees_a_fake_profile_that_is_gone_when_it_ends()
    {
        var result = await ShellRunner.RunAsync(EchoProfileCommand, Path.GetTempPath(), TimeSpan.FromSeconds(60));

        var seen = result.StandardOutput.Trim();
        Assert.True(result.Succeeded, result.StandardError);
        Assert.NotEqual(RealProfile, seen);
        Assert.Contains("autopilot-profiles", seen, StringComparison.Ordinal);
        Assert.False(Directory.Exists(seen));
    }

    [Fact]
    public async Task A_shell_command_that_asks_for_the_real_profile_gets_it()
    {
        var result = await ShellRunner.RunAsync(EchoProfileCommand, Path.GetTempPath(), TimeSpan.FromSeconds(60), isolateProfile: false);

        Assert.Equal(RealProfile, result.StandardOutput.Trim());
    }

    [Fact]
    public async Task A_missed_run_has_no_time_limit_sees_the_environment_of_catch_up_and_ends_on_cancel()
    {
        Assert.Equal(Timeout.InfiniteTimeSpan, ShellRunner.MissedRunTimeout);

        const string name = "AUTOPILOT_CATCHUP_TEST_VARIABLE";
        Environment.SetEnvironmentVariable(name, "set-for-catch-up");
        try
        {
            var echo = OperatingSystem.IsWindows() ? "echo %" + name + "%" : "echo $" + name;
            var seen = await ShellRunner.RunMissedAsync(echo, Path.GetTempPath(), CancellationToken.None);
            Assert.Equal("set-for-catch-up", seen.StandardOutput.Trim());
            Assert.False(seen.TimedOut);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var sleep = OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1" : "sleep 60";
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ShellRunner.RunMissedAsync(sleep, Path.GetTempPath(), cts.Token));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task The_default_launcher_of_the_gate_isolates_the_profile()
    {
        var launch = new ShellLaunch(EchoProfileCommand, Path.GetTempPath(), TimeSpan.FromSeconds(60), null, null);

        var result = await DefaultProcessLauncher.Instance.RunShellAsync(launch, CancellationToken.None);

        Assert.Contains("autopilot-profiles", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public void The_run_as_launcher_gives_the_other_account_none_of_the_persons_profile_variables()
    {
        var launch = new ShellLaunch("echo x", Path.GetTempPath(), null, new Dictionary<string, string?> { ["APPDATA"] = "C:/person" }, null);

        var startInfo = RunAsProcessLauncher.CreateStartInfo(launch);

        foreach (var name in new[] { "USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA" })
        {
            Assert.DoesNotContain(startInfo.Environment.Keys, k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
        }
    }
}
