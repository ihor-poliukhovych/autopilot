using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Pool;

namespace Autopilot.Core.Tests.Facts;

/// <summary>The setup cache keyed by lock file, and setup in the pool post-merge check.</summary>
public sealed class SetupStepTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-setup-" + Guid.NewGuid().ToString("N"));
    private string Checkout => Path.Combine(_root, "checkout");
    private string Cache => Path.Combine(_root, "cache");

    public SetupStepTests() => Directory.CreateDirectory(Checkout);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private int Runs => File.Exists(Path.Combine(Checkout, "count.txt")) ? File.ReadAllLines(Path.Combine(Checkout, "count.txt")).Length : 0;

    private Task<SetupOutcome> RunAsync(string command = "echo x>> count.txt") =>
        SetupStep.RunAsync(command, Checkout, Cache, TimeSpan.FromMinutes(1), null, null, CancellationToken.None);

    [Fact]
    public async Task Same_key_reuses_the_cache_and_skips_setup()
    {
        File.WriteAllText(Path.Combine(Checkout, "package-lock.json"), "{\"v\":1}");

        var first = await RunAsync();
        var second = await RunAsync();

        Assert.False(first.Skipped);
        Assert.True(second.Skipped);
        Assert.True(second.Ok);
        Assert.Equal(first.Key, second.Key);
        Assert.Equal(1, Runs);
    }

    [Fact]
    public async Task A_new_checkout_without_the_install_folder_runs_setup_again()
    {
        var command = "mkdir node_modules && echo x>> count.txt";
        File.WriteAllText(Path.Combine(Checkout, "package-lock.json"), "{\"v\":1}");
        await RunAsync(command);

        // The first checkout is deleted after use; the second one has the same lock file but no node_modules.
        Directory.Delete(Checkout, recursive: true);
        Directory.CreateDirectory(Checkout);
        File.WriteAllText(Path.Combine(Checkout, "package-lock.json"), "{\"v\":1}");
        var second = await RunAsync(command);

        Assert.False(second.Skipped);
        Assert.Equal(1, Runs);
        Assert.True(Directory.Exists(Path.Combine(Checkout, "node_modules")));

        // The same checkout still holds the result, so the third run is skipped.
        var third = await RunAsync(command);
        Assert.True(third.Skipped);
    }

    [Fact]
    public async Task A_new_checkout_without_a_deep_install_folder_runs_setup_again()
    {
        var command = "mkdir app\\site\\web\\node_modules && echo x>> count.txt";
        command = OperatingSystem.IsWindows() ? command : "mkdir -p app/site/web/node_modules && echo x>> count.txt";
        File.WriteAllText(Path.Combine(Checkout, "package-lock.json"), "{\"v\":1}");
        await RunAsync(command);

        Directory.Delete(Checkout, recursive: true);
        Directory.CreateDirectory(Checkout);
        File.WriteAllText(Path.Combine(Checkout, "package-lock.json"), "{\"v\":1}");
        var second = await RunAsync(command);

        Assert.False(second.Skipped);
        Assert.Equal(1, Runs);
        Assert.True(Directory.Exists(Path.Combine(Checkout, "app", "site", "web", "node_modules")));
        Assert.True((await RunAsync(command)).Skipped);
    }

    [Fact]
    public async Task A_marker_without_a_version_line_and_without_folders_is_not_a_hit()
    {
        File.WriteAllText(Path.Combine(Checkout, "package-lock.json"), "{\"v\":1}");
        var first = await RunAsync();
        Directory.CreateDirectory(Cache);
        // An older version wrote an empty marker when it saw no install folder.
        File.WriteAllText(Path.Combine(Cache, first.Key + ".ok"), string.Empty);

        var second = await RunAsync();

        Assert.False(second.Skipped);
        Assert.Equal(2, Runs);
    }

    [Fact]
    public async Task A_changed_lock_file_runs_setup_again()
    {
        var lockFile = Path.Combine(Checkout, "package-lock.json");
        File.WriteAllText(lockFile, "{\"v\":1}");
        await RunAsync();

        File.WriteAllText(lockFile, "{\"v\":2}");
        var again = await RunAsync();

        Assert.False(again.Skipped);
        Assert.Equal(2, Runs);
    }

    [Fact]
    public async Task A_changed_setup_command_runs_again()
    {
        File.WriteAllText(Path.Combine(Checkout, "requirements.txt"), "pytest\n");
        await RunAsync();

        var again = await RunAsync("echo y>> count.txt");

        Assert.False(again.Skipped);
        Assert.Equal(2, Runs);
    }

    [Fact]
    public async Task A_failed_setup_is_not_cached()
    {
        var first = await RunAsync("echo x>> count.txt && exit 1");
        var second = await RunAsync("echo x>> count.txt && exit 1");

        Assert.False(first.Ok);
        Assert.False(second.Skipped);
        Assert.Equal(2, Runs);
    }

    [Fact]
    public async Task Without_a_cache_folder_setup_always_runs()
    {
        await SetupStep.RunAsync("echo x>> count.txt", Checkout, null, TimeSpan.FromMinutes(1), null, null, CancellationToken.None);
        await SetupStep.RunAsync("echo x>> count.txt", Checkout, null, TimeSpan.FromMinutes(1), null, null, CancellationToken.None);

        Assert.Equal(2, Runs);
    }

    [Fact]
    public async Task Post_merge_check_runs_setup_before_build_and_test()
    {
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Setup = "echo setup>> ran.txt", Build = "echo build>> ran.txt", Test = "echo test>> ran.txt" },
        };

        var (ok, message) = await IntegrationService.BuildAndTestAsync(config, Checkout, CancellationToken.None, Cache);

        Assert.True(ok, message);
        Assert.Equal(["setup", "build", "test"], File.ReadAllLines(Path.Combine(Checkout, "ran.txt")).Select(l => l.Trim()).ToArray());
    }

    [Fact]
    public async Task Post_merge_check_runs_its_commands_with_the_gate_environment()
    {
        var print = OperatingSystem.IsWindows() ? "set" : "env";
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Setup = $"{print}>> env.txt", Build = $"{print}>> env.txt", Test = $"{print}>> env.txt" },
        };

        var (ok, message) = await IntegrationService.BuildAndTestAsync(config, Checkout, CancellationToken.None);

        Assert.True(ok, message);
        var lines = File.ReadAllLines(Path.Combine(Checkout, "env.txt")).Select(l => l.Trim()).ToArray();
        Assert.Equal(3, lines.Count(l => l == "MSBUILDDISABLENODEREUSE=1"));
        Assert.Equal(3, lines.Count(l => l == "DOTNET_CLI_USE_MSBUILD_SERVER=0"));
    }

    [Fact]
    public async Task Post_merge_check_reuses_the_setup_cache()
    {
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Setup = "echo setup>> ran.txt", Build = "echo build>> ran.txt", Test = "echo test>> ran.txt" },
        };

        await IntegrationService.BuildAndTestAsync(config, Checkout, CancellationToken.None, Cache);
        await IntegrationService.BuildAndTestAsync(config, Checkout, CancellationToken.None, Cache);

        var lines = File.ReadAllLines(Path.Combine(Checkout, "ran.txt")).Select(l => l.Trim()).ToArray();
        Assert.Equal(1, lines.Count(l => l == "setup"));
        Assert.Equal(2, lines.Count(l => l == "build"));
    }

    [Fact]
    public async Task Post_merge_check_stops_at_a_failing_setup_and_names_it()
    {
        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Setup = "echo SETUP-OUTPUT && exit 1", Build = "echo build>> ran.txt", Test = "echo test>> ran.txt" },
        };

        var (ok, message) = await IntegrationService.BuildAndTestAsync(config, Checkout, CancellationToken.None, Cache);

        Assert.False(ok);
        Assert.Contains("echo SETUP-OUTPUT && exit 1", message, StringComparison.Ordinal);
        Assert.Contains("SETUP-OUTPUT", message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(Checkout, "ran.txt")));
    }
}
