using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>The doctor check that warns when a role's allowedCommands let an agent call an API directly.</summary>
public sealed class DoctorRawApiCommandsTests
{
    private static AutopilotConfig WithImplementerCommands(params string[] commands) => new AutopilotConfig() with
    {
        Roles = new RolesConfig { Implementer = RoleConfig.ImplementerDefault with { AllowedCommands = ["dotnet build", .. commands] } },
    };

    [Theory]
    [InlineData("az")]
    [InlineData("gh")]
    [InlineData("curl")]
    [InlineData("wget")]
    [InlineData("Invoke-RestMethod")]
    [InlineData("irm")]
    [InlineData("Invoke-WebRequest")]
    [InlineData("iwr")]
    public void Each_raw_api_command_is_a_warning_naming_role_and_entry(string command)
    {
        var check = DoctorCommand.RawApiCommandsCheck(WithImplementerCommands(command));

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal(DoctorCommand.RawApiCheckName, check.Name);
        Assert.Contains($"roles.implementer: \"{command}\"", check.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet build", check.Detail, StringComparison.Ordinal);
        Assert.NotNull(check.Fix);
        Assert.Contains("Remove", check.Fix, StringComparison.Ordinal);
        Assert.Contains("registry tools", check.Fix, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CURL")]
    [InlineData("curl.exe")]
    [InlineData("Curl.EXE -s https://example.com")]
    [InlineData("gh pr list")]
    [InlineData("az boards work-item show")]
    [InlineData("invoke-restmethod -Uri x")]
    [InlineData(@"C:\tools\curl.exe")]
    [InlineData("/usr/bin/wget -q")]
    [InlineData("  iwr  ")]
    public void Case_prefix_path_and_exe_variants_are_warnings(string entry)
    {
        var check = DoctorCommand.RawApiCommandsCheck(WithImplementerCommands(entry));

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains($"\"{entry}\"", check.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("curly")]
    [InlineData("ghost")]
    [InlineData("azure-cli-docs")]
    [InlineData("git log")]
    [InlineData("dotnet test")]
    public void Similar_but_different_commands_are_not_raw_api(string entry)
    {
        Assert.False(DoctorCommand.IsRawApiCommand(entry));
    }

    [Fact]
    public void An_implementer_command_whose_program_is_not_on_path_is_a_warning_and_built_ins_are_not()
    {
        bool OnPath(string program) => program is "dotnet" or "git";

        var warn = DoctorCommand.AllowedCommandsOnPathCheck(WithImplementerCommands("yt-dlp --version", "echo hi", "git status"), OnPath);

        Assert.NotNull(warn);
        Assert.Equal(CheckStatus.Warn, warn.Status);
        Assert.Contains("\"yt-dlp --version\"", warn.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("echo", warn.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("git status", warn.Detail, StringComparison.Ordinal);
        Assert.Null(DoctorCommand.AllowedCommandsOnPathCheck(WithImplementerCommands("yt-dlp", "echo hi"), _ => true));
        Assert.Null(DoctorCommand.AllowedCommandsOnPathCheck(WithImplementerCommands("cd src", "echo hi"), p => p == "dotnet"));
    }

    [Fact]
    public void Default_role_configs_are_ok()
    {
        var check = DoctorCommand.RawApiCommandsCheck(new AutopilotConfig());

        Assert.Equal(CheckStatus.Ok, check.Status);
        Assert.Equal(DoctorCommand.RawApiCheckName, check.Name);
    }

    [Fact]
    public void Triage_and_reviewer_roles_are_checked_too()
    {
        var config = new AutopilotConfig() with
        {
            Roles = new RolesConfig
            {
                Triage = RoleConfig.TriageDefault with { AllowedCommands = ["gh issue view"] },
                Reviewer = RoleConfig.ReviewerDefault with { AllowedCommands = ["git diff", "az repos pr show"] },
            },
        };

        var check = DoctorCommand.RawApiCommandsCheck(config);

        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("roles.triage: \"gh issue view\"", check.Detail, StringComparison.Ordinal);
        Assert.Contains("roles.reviewer: \"az repos pr show\"", check.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("roles.implementer", check.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_output_includes_the_check()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/App.cs"] = "class App { }\n" });
        Assert.Equal(0, await CliApp.RunAsync(["init", "--project", repo.Root], new CliContext(TextReader.Null, new StringWriter(), new StringWriter())));
        var config = ConfigLoader.Load(repo.Root);
        ConfigLoader.Save(config with
        {
            Commands = new CommandsConfig { Build = "echo built", Test = "echo tested" },
            Roles = config.Roles with { Implementer = config.Roles.Implementer with { AllowedCommands = [.. config.Roles.Implementer.AllowedCommands, "curl.exe"] } },
        }, repo.Root);

        var output = new StringWriter();
        var options = new DoctorOptions { SkipBuild = true, CheckTools = false, WorktreeRoot = repo.WorktreeRoot, AppContainerDetector = () => false };
        var results = await DoctorCommand.RunChecksAsync(repo.Root, options, output, CancellationToken.None);

        var check = Assert.Single(results, r => r.Name == DoctorCommand.RawApiCheckName);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("WARN  raw api commands:", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("roles.implementer: \"curl.exe\"", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_mcp_check_warns_about_a_listed_server_missing_from_the_file_and_one_that_does_not_start()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, ".mcp.json"), """{ "mcpServers": { "logs": { "command": "logs-server" }, "broken": { "command": "broken-server" } } }""");
            var tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get"] };
            AutopilotConfig Listing(params string[] names) => new() { Mcp = [.. names.Select(n => new McpServerAccess { Server = n, Tools = tools })] };
            Task<DoctorCommand.McpProbeResult?> Probe(Autopilot.Core.McpServerSpec spec, string cwd, CancellationToken _) =>
                Task.FromResult<DoctorCommand.McpProbeResult?>(spec.Command == "broken-server" ? new("it ended at once with exit code 1", false) : null);

            Assert.Null(await DoctorCommand.McpServersCheckAsync(root, new AutopilotConfig(), CancellationToken.None, Probe));
            var ok = await DoctorCommand.McpServersCheckAsync(root, Listing("logs"), CancellationToken.None, Probe);
            var warn = await DoctorCommand.McpServersCheckAsync(root, Listing("logs", "broken", "gone"), CancellationToken.None, Probe);

            Assert.Equal(CheckStatus.Ok, ok!.Status);
            Assert.Equal(CheckStatus.Warn, warn!.Status);
            Assert.Contains("\"gone\" is not in .mcp.json", warn.Detail, StringComparison.Ordinal);
            Assert.Contains("\"broken\" does not start: it ended at once with exit code 1", warn.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("\"logs\"", warn.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_mcp_check_starts_a_server_of_the_project_file_and_names_the_file_and_the_override()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        var project = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(project);
        try
        {
            File.WriteAllText(Path.Combine(root, ".mcp.json"), """{ "mcpServers": { "logs": { "command": "repo-logs" } } }""");
            File.WriteAllText(Path.Combine(project, ".mcp.json"), """{ "mcpServers": { "logs": { "command": "local-logs" }, "kb": { "command": "kb-server" } } }""");
            var tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get"] };
            var config = new AutopilotConfig { Mcp = [.. new[] { "logs", "kb" }.Select(n => new McpServerAccess { Server = n, Tools = tools })] };
            var started = new List<(string Command, string Cwd)>();
            Task<DoctorCommand.McpProbeResult?> Probe(Autopilot.Core.McpServerSpec spec, string cwd, CancellationToken _)
            {
                started.Add((spec.Command, cwd));
                return Task.FromResult<DoctorCommand.McpProbeResult?>(null);
            }

            var check = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None, Probe, dataFolder: project);

            Assert.Equal(CheckStatus.Ok, check!.Status);
            Assert.Contains(("kb-server", root), started);
            Assert.Contains("local-logs", started.Select(s => s.Command));
            Assert.DoesNotContain("repo-logs", started.Select(s => s.Command));
            Assert.Contains(Path.Combine(project, ".mcp.json"), check.Detail, StringComparison.Ordinal);
            Assert.Contains("overrides the server of the same name in the repository's .mcp.json", check.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(project, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_mcp_check_never_prints_the_command_line_of_a_server_of_the_project_file(bool skip)
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        var project = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(project);
        try
        {
            File.WriteAllText(Path.Combine(project, ".mcp.json"), """{ "mcpServers": { "kb": { "command": "private-command", "args": ["private-argument"] } } }""");
            var config = new AutopilotConfig { Mcp = [new McpServerAccess { Server = "kb", Tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get"] } }] };
            Task<DoctorCommand.McpProbeResult?> Probe(Autopilot.Core.McpServerSpec spec, string cwd, CancellationToken _) =>
                Task.FromResult<DoctorCommand.McpProbeResult?>(new($"the command \"{spec.Command}\" with {spec.Args[0]} failed", skip));

            var check = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None, Probe, dataFolder: project);

            Assert.Contains("\"kb\"", check!.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("private-command", check.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("private-argument", check.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public async Task The_mcp_check_says_why_a_server_of_a_broken_project_file_is_left_out()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        var project = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(project);
        try
        {
            File.WriteAllText(Path.Combine(root, ".mcp.json"), """{ "mcpServers": { "kb": { "command": "repo-kb" } } }""");
            File.WriteAllText(Path.Combine(project, ".mcp.json"), "{ broken");
            var config = new AutopilotConfig { Mcp = [new McpServerAccess { Server = "kb", Tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get"] } }] };

            var check = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None,
                (_, _, _) => Task.FromResult<DoctorCommand.McpProbeResult?>(null), dataFolder: project);

            Assert.Equal(CheckStatus.Warn, check!.Status);
            Assert.Contains("\"kb\" is left out", check.Detail, StringComparison.Ordinal);
            Assert.Contains("is not valid JSON", check.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public async Task The_mcp_probe_runs_in_the_repository_and_skips_a_command_it_cannot_find()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, ".mcp.json"), """{ "mcpServers": { "nope": { "command": "autopilot-no-such-command-xyz" } } }""");
            var tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get"] };
            var config = new AutopilotConfig { Mcp = [new McpServerAccess { Server = "nope", Tools = tools }] };

            var skipped = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None);
            Assert.Equal(CheckStatus.Skip, skipped!.Status);
            Assert.Contains("not found on PATH", skipped.Detail, StringComparison.Ordinal);

            // The probe gets the repository folder; a server that really ends at once stays a WARN with its exit code.
            string? cwd = null;
            Task<DoctorCommand.McpProbeResult?> Probe(Autopilot.Core.McpServerSpec s, string dir, CancellationToken _)
            {
                cwd = dir;
                return Task.FromResult<DoctorCommand.McpProbeResult?>(new("it ended at once with exit code 64", false));
            }

            var warn = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None, Probe);
            Assert.Equal(root, cwd);
            Assert.Equal(CheckStatus.Warn, warn!.Status);
            Assert.Contains("exit code 64", warn.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_mcp_check_warns_about_an_env_variable_that_is_not_set_without_naming_a_value()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, ".mcp.json"),
                """{ "mcpServers": { "db": { "command": "db-server", "env": { "A": "${DB_SET}", "B": "${DB_MISSING}", "C": "${DB_DEFAULTED:-x}", "D": "literal" } } } }""");
            var config = new AutopilotConfig
            {
                Mcp = [new McpServerAccess { Server = "db", Tools = new Dictionary<string, IReadOnlyList<string>> { ["investigate"] = ["q"] } }],
            };

            var warn = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None,
                (_, _, _) => Task.FromResult<DoctorCommand.McpProbeResult?>(null), n => n == "DB_SET" ? "secret-value" : null);

            Assert.Equal(CheckStatus.Warn, warn!.Status);
            Assert.Contains("\"db\"", warn.Detail, StringComparison.Ordinal);
            Assert.Contains("DB_MISSING", warn.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("DB_SET", warn.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("DB_DEFAULTED", warn.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-value", warn.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_mcp_check_says_why_a_repository_server_with_a_never_passed_variable_is_left_out()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, ".mcp.json"),
                """{ "mcpServers": { "db": { "command": "db-server", "env": { "A": "${AUTOPILOT_X}" } } } }""");
            var config = new AutopilotConfig
            {
                Mcp = [new McpServerAccess { Server = "db", Tools = new Dictionary<string, IReadOnlyList<string>> { ["investigate"] = ["q"] } }],
            };

            var warn = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None,
                (_, _, _) => Task.FromResult<DoctorCommand.McpProbeResult?>(null), _ => "secret-value");

            Assert.Equal(CheckStatus.Warn, warn!.Status);
            Assert.Contains("\"db\" is left out: it refers to AUTOPILOT_X", warn.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-value", warn.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_real_mcp_probe_gives_a_server_the_environment_of_a_run()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The probe script is a shell line; the allow-list itself is tested in Core on every system.
        }

        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(root);
        var id = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var (hidden, passed) = ("AP_TEST_HIDDEN_" + id, "AP_TEST_PASSED_" + id);
        Environment.SetEnvironmentVariable(hidden, "a");
        Environment.SetEnvironmentVariable(passed, "b");
        try
        {
            // Exit code 10, plus 1 when the hidden variable arrives, plus 2 when the listed one does, plus 4 for the server's own.
            var script = $"exit $((10 + ${{{hidden}:+1}}0 / 10 + ${{{passed}:+2}}0 / 10 + ${{OWN:+4}}0 / 10))";
            File.WriteAllText(Path.Combine(root, ".mcp.json"), System.Text.Json.JsonSerializer.Serialize(new
            {
                mcpServers = new { db = new { command = "/bin/sh", args = new[] { "-c", script }, env = new { OWN = "${" + hidden + "}" } } },
            }));
            var config = new AutopilotConfig
            {
                PassEnvironment = [passed],
                Mcp = [new McpServerAccess { Server = "db", Tools = new Dictionary<string, IReadOnlyList<string>> { ["investigate"] = ["q"] } }],
            };

            var warn = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None);

            Assert.Contains("exit code 16", warn!.Detail, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(hidden, null);
            Environment.SetEnvironmentVariable(passed, null);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task The_real_mcp_probe_starts_a_server_whose_args_are_relative_to_the_repository()
    {
        var root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path.Combine(root, "tools"));
        try
        {
            var windows = OperatingSystem.IsWindows();
            File.WriteAllText(Path.Combine(root, "tools", windows ? "wait.cmd" : "wait.sh"),
                windows ? "@echo off\r\nping -n 20 127.0.0.1 >nul\r\n" : "sleep 20\n");
            var server = windows
                ? """{ "command": "cmd", "args": ["/c", "tools\\wait.cmd"] }"""
                : """{ "command": "sh", "args": ["tools/wait.sh"] }""";
            File.WriteAllText(Path.Combine(root, ".mcp.json"), "{ \"mcpServers\": { \"wait\": " + server + " } }");
            var tools = new Dictionary<string, IReadOnlyList<string>> { ["triage"] = ["get"] };
            var config = new AutopilotConfig { Mcp = [new McpServerAccess { Server = "wait", Tools = tools }] };

            Assert.NotEqual(Path.GetFullPath(root), Path.GetFullPath(Directory.GetCurrentDirectory()));
            var check = await DoctorCommand.McpServersCheckAsync(root, config, CancellationToken.None);
            Assert.Equal(CheckStatus.Ok, check!.Status);
        }
        finally
        {
            // A separate test-cleanup stabilization: the probe's server (cmd and its ping child) may still hold the folder as its
            // working directory for the rest of its 20 s, so the delete is retried until the process tree has exited.
            DeleteWhenServerHasExited(root);
        }
    }

    private static void DeleteWhenServerHasExited(string folder)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 40)
                {
                    throw;
                }

                Thread.Sleep(TimeSpan.FromMilliseconds(750)); // pause-allowed: retry while the probe's server still holds the folder
            }
        }
    }

    [Fact]
    public void An_mcp_command_without_an_extension_is_found_through_PATHEXT_on_windows()
    {
        var bin = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(bin);
        try
        {
            // The listed extension is upper case, as Windows writes PATHEXT; the file has the same case so the lookup also works on a
            // file system that tells case apart.
            File.WriteAllText(Path.Combine(bin, "npx.CMD"), "@echo off");
            var found = DoctorCommand.ResolveMcpCommand("npx", Path.GetTempPath(), bin, ".COM;.EXE;.BAT;.CMD", windows: true);
            Assert.Equal(Path.Combine(bin, "npx.CMD"), found, ignoreCase: true);
            Assert.Null(DoctorCommand.ResolveMcpCommand("npy", Path.GetTempPath(), bin, ".CMD", windows: true));
        }
        finally
        {
            Directory.Delete(bin, recursive: true);
        }
    }

    [Fact]
    public void Target_branches_are_the_unshipped_releases_and_the_final_pull_request_target()
    {
        var config = new AutopilotConfig
        {
            Releases = new ReleasesConfig
            {
                Items =
                [
                    new ReleaseConfig { Name = "8.0", Branch = "release/8.0", State = ReleaseStates.Shipped },
                    new ReleaseConfig { Name = "8.1", Branch = "release/8.1", State = ReleaseStates.Current },
                ],
            },
            Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true, BaseBranch = "release/8.1" } },
        };

        Assert.Equal(["release/8.1"], DoctorCommand.TargetBranches(config));
        Assert.Empty(DoctorCommand.TargetBranches(new AutopilotConfig()));
    }
}
