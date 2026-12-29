using Autopilot.Core.Mcp;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Mcp;

/// <summary>The project's own .mcp.json (ADR 0280) fails closed: no code from a worktree and no silent use of the repository's server.</summary>
public sealed class LocalMcpFileTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public LocalMcpFileTests()
    {
        Directory.CreateDirectory(Repo);
        Directory.CreateDirectory(Project);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Repo => Path.Combine(_temp, "repo");

    private string Project => Path.Combine(_temp, "ws", "projects", "p");

    private void Local(string json) => File.WriteAllText(Path.Combine(Project, ".mcp.json"), json);

    private void Repository(string json) => File.WriteAllText(Path.Combine(Repo, ".mcp.json"), json);

    private static string Server(string command, params string[] args) =>
        $$"""{ "mcpServers": { "kb": { "command": "{{command}}", "args": [{{string.Join(", ", args.Select(a => $"\"{a}\""))}}] } } }""";

    private ProjectMcpAccess Resolve(params string[] names) =>
        ProjectMcpAccess.Resolve(names.ToDictionary(n => n, _ => (IReadOnlyList<string>)["get"]), Repo, Project);

    private string Record(ProjectMcpAccess access)
    {
        var folder = Path.Combine(_temp, "run", Guid.NewGuid().ToString("N")[..8]);
        access.Write(folder, "build");
        return File.ReadAllText(Path.Combine(folder, ProjectMcpAccess.FileName));
    }

    [Theory]
    [InlineData("node", "server.js")]
    [InlineData("node", "tools/server.js")]
    [InlineData("node", "server")]
    [InlineData("kb-server", "--config=cfg.json")]
    [InlineData("kb-server", "data/index")]
    [InlineData("bin/server", "-y")]
    public void A_relative_path_that_names_nothing_in_the_folder_of_the_file_leaves_the_server_out(string command, string arg)
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" } } }""");
        Local(Server(command, arg));

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        Assert.Equal(["kb"], access.Missing);
        Assert.Contains("problems", Record(access), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docker", "run", "mcp/server")]
    [InlineData("podman", "run", "mcp/server")]
    [InlineData("/usr/bin/docker", "run", "-i", "--rm", "-e", "KEY=v", "mcp/server")]
    [InlineData("podman", "run", "-it", "--name=kb", "--env", "A=b", "ghcr.io/owner/repo:1.0")]
    [InlineData("docker", "run", "--", "owner/repo")]
    [InlineData("docker.exe", "run", "ghcr.io/owner/repo:1.0")]
    [InlineData("podman", "run", "localhost:5000/owner/repo")]
    [InlineData("docker", "run", "owner/repo@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void An_image_after_docker_or_podman_run_is_passed_on_unchanged(string command, params string[] args)
    {
        Local(Server(command, args));

        var access = Resolve("kb");

        Assert.Equal(args, access.Servers["kb"].Args);
    }

    [Theory]
    [InlineData("docker", "run", "-v", "./data:/data", "mcp/server")]
    [InlineData("docker", "run", "--volume=./data:/data", "mcp/server")]
    [InlineData("podman", "run", "--mount", "type=bind,src=./d,dst=/d", "mcp/server")]
    [InlineData("docker", "run", "--env-file", "./x.env", "mcp/server")]
    [InlineData("docker", "run", "--env-file=./x.env", "mcp/server")]
    [InlineData("docker", "run", "-v", "./data:/data")]
    [InlineData("docker", "run", "--unknown-option", "./x", "mcp/server")]
    [InlineData("docker", "run", "mcp/server", "data/index")]
    [InlineData("docker", "run", "./image")]
    [InlineData("docker", "exec", "mcp/server")]
    [InlineData("docker", "mcp/server")]
    [InlineData("kb-server", "run", "mcp/server")]
    public void A_path_or_a_slash_value_other_than_the_image_is_still_judged(string command, params string[] args)
    {
        Local(Server(command, args));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Theory]
    [InlineData("docker-archive:./img.tar")]
    [InlineData("docker-archive:sub/img.tar")]
    [InlineData("oci-archive:./img.tar")]
    [InlineData("oci:out/layout")]
    [InlineData("dir:./imagedir")]
    [InlineData("tarball:./root.tar")]
    [InlineData("sif:./img.sif")]
    [InlineData("containers-storage:x/y")]
    [InlineData("docker-archive:img.tar")]
    [InlineData("dir:imagedir")]
    [InlineData("docker:image")]
    [InlineData("docker://mcp/server")]
    [InlineData("docker-daemon:image:1.0")]
    [InlineData("oci:layout")]
    [InlineData("oci-archive:img.tar")]
    [InlineData("containers-storage:image")]
    [InlineData("ostree:image")]
    [InlineData("sif:img.sif")]
    [InlineData("tarball:root.tar")]
    [InlineData("oci:123/x")]
    [InlineData("${KB_UNSET_REFERENCE:-dir:imagedir}")]
    [InlineData("mcp//server")]
    [InlineData("mcp/server/")]
    [InlineData("mcp/./server")]
    [InlineData("mcp/../server")]
    [InlineData("mcp/a..b")]
    [InlineData("Mcp/Server")]
    [InlineData("owner/localhost:5000/repo")]
    [InlineData("localhost:port/repo")]
    [InlineData("owner/repo:a/b")]
    [InlineData("owner/repo@sha256:abc")]
    public void What_is_not_a_registry_image_name_in_the_image_position_leaves_the_server_out(string image)
    {
        Local(Server("podman", "run", "--rm", image));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Fact]
    public void A_tag_of_more_than_128_characters_is_not_a_registry_image_name()
    {
        Local(Server("docker", "run", "owner/repo:" + new string('a', 129)));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Theory]
    [InlineData("docker.cmd")]
    [InlineData("podman.bat")]
    [InlineData("/usr/bin/docker.cmd")]
    [InlineData("tools/docker")]
    public void Only_docker_or_podman_by_name_or_full_path_passes_an_image_on(string command)
    {
        Directory.CreateDirectory(Path.Combine(Project, "tools"));
        File.WriteAllText(Path.Combine(Project, "tools", "docker"), string.Empty);
        Local(Server(command, "run", "mcp/server"));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Fact]
    public void An_image_name_that_names_a_file_next_to_the_local_file_is_judged_as_a_path()
    {
        Directory.CreateDirectory(Path.Combine(Project, "mcp"));
        File.WriteAllText(Path.Combine(Project, "mcp", "server"), string.Empty);
        Local(Server("docker", "run", "mcp/server"));

        Assert.Equal(["run", Path.Combine(Project, "mcp", "server")], Resolve("kb").Servers["kb"].Args);
    }

    [Fact]
    public void What_names_a_file_or_folder_next_to_the_local_file_becomes_a_full_path()
    {
        Directory.CreateDirectory(Path.Combine(Project, "bin"));
        Directory.CreateDirectory(Path.Combine(Project, "data"));
        foreach (var name in new[] { "server.js", "cfg.json", Path.Combine("bin", "run") })
        {
            File.WriteAllText(Path.Combine(Project, name), string.Empty);
        }

        Local(Server("bin/run", "server.js", "data", "--config=cfg.json", "-y", "@scope/pkg", "https://example.org/x", "${KB_UNSET_REFERENCE}"));
        var kb = Resolve("kb").Servers["kb"];
        Assert.Equal(Path.Combine(Project, "bin", "run"), kb.Command);
        Assert.Equal([Path.Combine(Project, "server.js"), Path.Combine(Project, "data"), "--config=" + Path.Combine(Project, "cfg.json"),
            "-y", "@scope/pkg", "https://example.org/x", "${KB_UNSET_REFERENCE}"], kb.Args);

        Local(Server("node", "server"));
        Assert.Equal([Path.Combine(Project, "server.js")], Resolve("kb").Servers["kb"].Args);
    }

    [Theory]
    [InlineData("cmd", "/c", "run-server")]
    [InlineData("cmd", "/c", "npx", "-y", "pkg")]
    [InlineData("CMD.EXE", "/C", "run-server")]
    [InlineData("bash", "start")]
    [InlineData("sh", "start")]
    [InlineData("zsh", "-c", "start now")]
    [InlineData("dash", "start")]
    [InlineData("pwsh", "-Command", "start")]
    [InlineData("powershell.exe", "-NoProfile", "-File", "start")]
    [InlineData("PowerShell", "start")]
    [InlineData("bash")]
    public void A_shell_that_would_run_something_from_the_worktree_leaves_the_server_out(string command, params string[] args)
    {
        Local(Server(command, args));

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        Assert.Contains("shell", Record(access), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("cmd", "/c")]
    [InlineData("cmd.exe", "/d", "/s", "/c")]
    [InlineData("bash")]
    [InlineData("sh", "-c")]
    [InlineData("zsh")]
    [InlineData("dash", "-e")]
    [InlineData("pwsh", "-NoProfile", "-File")]
    [InlineData("powershell", "-ExecutionPolicy", "Bypass", "-File")]
    public void A_shell_that_runs_a_full_path_that_exists_is_kept(string command, params string[] options)
    {
        var script = Path.Combine(Project, "start-server");
        File.WriteAllText(script, string.Empty);
        var args = options.Append(script.Replace('\\', '/')).ToArray();
        Local(Server(command, args));

        Assert.Equal(args, Resolve("kb").Servers["kb"].Args);
    }

    [Theory]
    [InlineData("cmd", "/c", "{script}", "&", "run-server")]
    [InlineData("sh", "-c", "{script}; run-server")]
    [InlineData("pwsh", "-c", "{script}")]
    public void A_shell_with_more_than_the_full_path_is_left_out(string command, params string[] args)
    {
        var script = Path.Combine(Project, "start-server").Replace('\\', '/');
        File.WriteAllText(script, string.Empty);
        Local(Server(command, [.. args.Select(a => a.Replace("{script}", script, StringComparison.Ordinal))]));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_bare_command_is_found_only_in_full_folders_of_PATH(bool windows)
    {
        var folder = Path.Combine(_temp, "bin");
        Directory.CreateDirectory(folder);
        var program = Path.Combine(folder, windows ? "kb-tool.cmd" : "kb-tool");
        File.WriteAllText(program, string.Empty);
        var path = string.Join(Path.PathSeparator, "", ".", "relative/bin", folder);

        Assert.Equal(program, LocalMcpFile.OnPath("kb-tool", path, windows), ignoreCase: true);
        // A file of the current folder is not found through an empty or a relative entry.
        const string here = "Autopilot.Core.dll";
        Assert.True(File.Exists(here));
        Assert.Null(LocalMcpFile.OnPath(here, string.Join(Path.PathSeparator, "", "."), windows));
    }

    [Fact]
    public void A_bare_command_of_the_local_file_is_written_as_the_full_path_from_PATH()
    {
        Local(Server("dotnet", "--info"));

        var command = Resolve("kb").Servers["kb"].Command;

        Assert.True(Path.IsPathFullyQualified(command), command);
        Assert.Equal("dotnet", Path.GetFileNameWithoutExtension(command), ignoreCase: true);
    }

    [Theory]
    [InlineData("env", "node")]
    [InlineData("/usr/bin/env", "kb-server")]
    [InlineData("wsl", "kb-server")]
    [InlineData("WSL.EXE", "kb-server")]
    [InlineData("busybox", "sh")]
    [InlineData("fish", "start")]
    [InlineData("deno", "run", "server.ts")]
    [InlineData("tsx", "server.ts")]
    [InlineData("tsx.cmd", "server.ts")]
    [InlineData("npm", "run", "server")]
    [InlineData("npm.cmd", "--silent", "run", "server")]
    [InlineData("npm", "run-script", "server")]
    [InlineData("npm", "start")]
    [InlineData("bun", "run", "server")]
    [InlineData("python3.12", "server.py")]
    [InlineData("python2", "server.py")]
    [InlineData("node22", "server.js")]
    [InlineData("ruby3.2", "server.rb")]
    [InlineData("php8.3", "server.php")]
    [InlineData("/usr/bin/perl5.36", "server.pl")]
    [InlineData("npm", "--", "run", "server")]
    [InlineData("npm", "run-s", "server")]
    [InlineData("npm", "--workspace", "x", "run", "server")]
    [InlineData("npm", "${KB_UNSET_REFERENCE:-run}", "server")]
    [InlineData("npm", "install-test")]
    [InlineData("npm", "exec", "-c", "npm run server")]
    [InlineData("npm", "exec", "--call=server")]
    [InlineData("npm")]
    [InlineData("bun", "server.ts")]
    [InlineData("bun", "start")]
    [InlineData("bun", "--preload", "server.ts", "server.js")]
    [InlineData("npm", "exec")]
    [InlineData("npm", "exec", "-yc", "server")]
    [InlineData("npm", "exec", "---call", "server")]
    [InlineData("npm", "exec", "--package=./x", "--", "server")]
    [InlineData("npm", "exec", "--package=../x", "--", "server")]
    [InlineData("npm", "exec", "--package=/x", "--", "server")]
    [InlineData("npm", "exec", "--package", "x/y", "--", "server")]
    [InlineData("npm", "exec", "--package", "file:../x", "--", "server")]
    [InlineData("npm", "exec", "--package=git+https://h/x.git", "--", "server")]
    [InlineData("npm", "exec", "--package=github:o/x", "--", "server")]
    [InlineData("npm", "exec", "--package=https://h/x.tgz", "--", "server")]
    [InlineData("npm", "exec", "--package=x.tgz", "--", "server")]
    [InlineData("npm", "exec", "--package=.x", "--", "server")]
    [InlineData("npm", "exec", "--package", "kb@.", "--", "kb")]
    [InlineData("npm", "exec", "--package=kb@..", "--", "kb")]
    [InlineData("npm", "exec", "--package", "kb@.x", "--", "kb")]
    [InlineData("npm", "exec", "--package=${KB_UNSET_REFERENCE:-./x}", "--", "server")]
    [InlineData("npm", "exec", "--package=a", "-c", "server")]
    [InlineData("npm", "exec", "--package", "a", "-yc", "x")]
    [InlineData("npm", "exec", "--package", "a", "--call", "x")]
    [InlineData("npm", "exec", "--package", "a", "${KB_UNSET_REFERENCE:--c}", "x")]
    [InlineData("npm", "exec", "kb-server", "--package")]
    [InlineData("npm", "exec", "--package", "--", "server")]
    [InlineData("npm", "exec", "-p", "a", "--", "b")]
    [InlineData("npm", "exec", "-p=a", "--", "b")]
    [InlineData("npm", "exec", "-p", "@scope/name", "--", "b")]
    [InlineData("npm", "exec", "-p", "name@1.2.3", "--", "b")]
    [InlineData("npm", "exec", "-p", "@scope/name@^1", "--", "b")]
    // The arguments are put into the JSON text as they are, so \\n is a line break in the value npm gets.
    [InlineData("npm", "exec", "--package=x.tgz\\n", "--", "server")]
    [InlineData("npm", "exec", "--package=a@x.tar.gz\\n", "--", "server")]
    [InlineData("npm", "exec", "--package", "x.tgz\\n", "--", "server")]
    [InlineData("npm", "exec", "--package", "a@x.tar.gz\\n", "--", "server")]
    [InlineData("npm", "exec", "--package=a\\n", "--", "server")]
    [InlineData("npm", "exec", "--package", "a\\n", "--", "server")]
    [InlineData("npm", "exec", "--package=@\u212Ab/a", "--", "server")]
    [InlineData("npm", "exec", "--package=\u212Ab", "--", "server")]
    [InlineData("npm", "exec", "--package", "@a/\u212Ab", "--", "server")]
    [InlineData("npm", "exec", "--package=a", "--", "@s/x")]
    [InlineData("npm", "exec", "--package", "a", "--", "@s/x")]
    [InlineData("npm", "exec", "--package=a", "@s/x")]
    [InlineData("npm", "exec", "--package=@s/x", "--", "@s/x")]
    [InlineData("npm", "exec", "--package=a", "--", "a://b")]
    [InlineData("npm", "exec", "--package=a", "--", "x/y")]
    [InlineData("npm", "exec", "--package=a", "--", "x\\\\y")]
    [InlineData("npm", "exec", "--package=a", "--", "/opt/kb/server")]
    [InlineData("npm", "exec", "--package=a", "--", "x=y")]
    [InlineData("npm", "exec", "--package=a", "--", "b@1")]
    [InlineData("npm", "exec", "--package=a", "--", "b\\n")]
    [InlineData("npm", "exec", "--package=a", "--", "\u212Ab")]
    [InlineData("npm", "exec", "--package=a", "--", "node.")]
    [InlineData("npm", "exec", "--package=a", "--", "node", "server")]
    [InlineData("npm", "exec", "--package=a", "python3", "server.py")]
    [InlineData("npm", "exec", "--package=a", "--", "node22", "server")]
    [InlineData("npm", "exec", "--package=a", "--", "NODE.exe", "server")]
    [InlineData("npm", "exec", "--package=a", "--", "sh", "-c", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "cmd", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "pwsh", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "npx", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "npm", "start")]
    [InlineData("npm", "exec", "--package=a", "--", "bun", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "env", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "eval", "x")]
    [InlineData("npm", "exec", "--package=a", "--", "exec", "node", "server")]
    [InlineData("npm", "exec", "--package=a", "--offline", "true", "node", "server")]
    [InlineData("npm", "exec", "--package=a", "--")]
    [InlineData("npm", "exec", "--package=a")]
    [InlineData("npm", "exec", "${KB_UNSET_REFERENCE:-server}", "kb-server")]
    [InlineData("npm", "exec", "kb-server", "-yc", "server")]
    [InlineData("npm", "exec", "kb-server", "${KB_UNSET_REFERENCE:-server}")]
    public void A_launcher_that_cannot_be_checked_leaves_the_server_out(string command, params string[] args)
    {
        // The files the arguments name are there, so only the launcher is what leaves the server out.
        foreach (var name in new[] { "server", "server.ts", "server.py", "server.js", "server.rb", "server.php", "server.pl", "run" })
        {
            File.WriteAllText(Path.Combine(Project, name), string.Empty);
        }

        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" } } }""");
        Local(Server(command, args));

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        Assert.Equal(["kb"], access.Missing);
        Assert.Contains("launcher", Record(access), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("exec")]
    [InlineData("x")]
    public void A_left_out_npm_exec_says_how_to_write_it(string verb)
    {
        Local(Server("npm", verb, "kb-server", "--port", "1"));

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        var record = Record(access);
        Assert.Contains("npm exec pkg -- --port 1", record, StringComparison.Ordinal);
        Assert.Contains("plain registry name", record, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("npm", "exec", "kb-server", "start")]
    [InlineData("npm", "--version")]
    [InlineData("npm", "-y", "exec", "kb-server")]
    [InlineData("npm", "exec", "--yes", "@scope/server", "--", "--port", "1")]
    [InlineData("npm", "exec", "--", "kb-server", "-c", "x")]
    [InlineData("npm", "x", "kb-server")]
    [InlineData("npm", "exec", "--package=a", "--", "b")]
    [InlineData("npm", "exec", "--package", "a", "--", "b")]
    [InlineData("npm", "exec", "--package=kb", "server")]
    [InlineData("npm", "exec", "--package=a", "b")]
    [InlineData("npm", "exec", "--package=a", "b-server.v2_x", "--", "node", "-c", "x")]
    [InlineData("npm", "exec", "--package", "@scope/name", "--", "b")]
    [InlineData("npm", "exec", "--package=name@1.2.3", "--", "b")]
    [InlineData("npm", "exec", "--package", "@scope/name@^1", "--", "b")]
    [InlineData("bun", "x", "kb-server")]
    [InlineData("bun", "--version")]
    [InlineData("python3", "-m", "kb")]
    [InlineData("envoy", "serve")]
    public void A_program_that_is_not_such_a_launcher_is_kept(string command, params string[] args)
    {
        Local(Server(command, args));

        Assert.Equal(["kb"], Resolve("kb").Servers.Keys);
    }

    [Theory]
    [InlineData("-c", "php.ini", "server")]
    [InlineData("-e", "server")]
    public void A_php_option_that_is_not_code_does_not_end_the_check_of_the_script(params string[] args)
    {
        File.WriteAllText(Path.Combine(Project, "php.ini"), string.Empty);
        Local(Server("php", args));
        Assert.Empty(Resolve("kb").Servers);

        File.WriteAllText(Path.Combine(Project, "server.py"), string.Empty);
        Assert.Equal(Path.Combine(Project, "server.py"), Resolve("kb").Servers["kb"].Args[^1]);
    }

    [Theory]
    [InlineData("tools/server.js")]
    [InlineData("./server")]
    [InlineData("..")]
    [InlineData("server.js")]
    [InlineData("data")]
    [InlineData("-r./hook")]
    public void An_argument_that_is_a_reference_to_a_relative_path_leaves_the_server_out_without_the_value(string value)
    {
        Directory.CreateDirectory(Path.Combine(Project, "data"));
        foreach (var arg in new[] { "${KB_UNSET_REFERENCE:-" + value + "}", "--config=${KB_UNSET_REFERENCE:-" + value + "}" })
        {
            Local(Server("kb-server", arg));

            var access = Resolve("kb");

            Assert.Empty(access.Servers);
            var record = Record(access);
            Assert.Contains("argument (number 1)", record, StringComparison.Ordinal);
            if (value.Length > 2)
            {
                Assert.DoesNotContain(value, record, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("a-key")]
    [InlineData("https://example.org/x")]
    [InlineData("@scope/pkg")]
    public void An_argument_that_is_a_reference_to_no_path_stays_as_written(string value)
    {
        var arg = "${KB_UNSET_REFERENCE:-" + value + "}";
        Local(Server("kb-server", arg));

        Assert.Equal([arg], Resolve("kb").Servers["kb"].Args);
    }

    [Theory]
    [InlineData("--config=server.json")]
    [InlineData("--config=conf/server.json")]
    [InlineData("--config=data")]
    public void A_reference_to_an_option_with_a_relative_path_leaves_the_server_out(string value)
    {
        Directory.CreateDirectory(Path.Combine(Project, "data"));
        Local(Server("kb-server", "${KB_UNSET_REFERENCE:-" + value + "}"));

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        Assert.DoesNotContain(value, Record(access), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("${KB_UNSET_REFERENCE:---config=@a/b.json}")]
    [InlineData("${PATH:---config=conf/x.json}")]
    [InlineData("${PATH:---config=conf\\\\x.json}")]
    public void A_default_that_is_a_relative_path_after_an_equals_sign_leaves_the_server_out(string arg)
    {
        Local(Server("kb-server", arg));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Fact]
    public void A_reference_to_an_option_without_a_relative_path_stays_as_written()
    {
        var full = Path.Combine(Project, "server.json").Replace('\\', '/');
        var args = new[] { "${KB_UNSET_REFERENCE:---mode=fast}", "${KB_UNSET_REFERENCE:---config=" + full + "}", "${KB_UNSET_REFERENCE:---verbose}" };
        Local(Server("kb-server", args));

        Assert.Equal(args, Resolve("kb").Servers["kb"].Args);
    }

    [Fact]
    public void A_local_entry_with_a_cwd_is_left_out_because_Claude_Code_ignores_it()
    {
        Local("""{ "mcpServers": { "kb": { "command": "kb-server", "cwd": "work" } } }""");

        var access = Resolve("kb");

        Assert.Empty(access.Servers);
        Assert.Contains("cwd", Record(access), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "mcpServers": { "kb": { "command": "kb-server", "env": { "T": "secret-value" } }, }""")]
    [InlineData("""[ "secret-value" ]""")]
    [InlineData("""{ "mcpServer": {} }""")]
    [InlineData("""{ "mcpServers": [] }""")]
    public void A_broken_local_file_gives_no_listed_server_from_the_repository_and_says_why_without_values(string local)
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" }, "db": { "command": "repo-db" } } }""");
        Local(local);

        var access = Resolve("kb", "db");

        Assert.Empty(access.Servers);
        Assert.Empty(access.Tools);
        Assert.Equal(["kb", "db"], access.Missing);
        var record = Record(access);
        Assert.Contains(".mcp.json", record, StringComparison.Ordinal);
        Assert.Contains("problems", record, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", record, StringComparison.Ordinal);
    }

    [Fact]
    public void A_local_file_that_cannot_be_read_fails_closed()
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" } } }""");
        Directory.CreateDirectory(Path.Combine(Project, ".mcp.json"));

        Assert.Empty(Resolve("kb").Servers);
    }

    [Theory]
    [InlineData("\"text\"")]
    [InlineData("""{ "url": "https://example.org/mcp", "type": "http" }""")]
    [InlineData("""{ "command": 5 }""")]
    [InlineData("""{ "command": "kb-server", "args": "one" }""")]
    [InlineData("""{ "command": "kb-server", "args": [1] }""")]
    [InlineData("""{ "command": "kb-server", "env": [] }""")]
    public void A_broken_entry_blocks_only_its_own_name(string entry)
    {
        Repository("""{ "mcpServers": { "kb": { "command": "repo-kb" }, "db": { "command": "repo-db" } } }""");
        Local($$"""{ "mcpServers": { "kb": {{entry}} } }""");

        var access = Resolve("kb", "db");

        Assert.Equal(["db"], access.Servers.Keys);
        Assert.Equal(["kb"], access.Missing);
    }

    [Theory]
    [InlineData("""{ "mcpServers": { "db": { "command": "local-db" } } }""", "local-db")]
    [InlineData("""{ broken""", null)]
    public async Task A_schedule_takes_the_server_it_records(string local, string? expected)
    {
        Repository("""{ "mcpServers": { "db": { "command": "repo-db" } } }""");
        Local(local);
        var store = new PromptScheduleStore(new Ws(Path.Combine(_temp, "ws")), "p");
        store.Add(new PromptSchedule("s", "S", "Say hello.", "daily", "23:59") { McpServers = ["db"] });
        var agent = new Recorder();
        IReadOnlyList<Autopilot.Core.Config.McpServerAccess> mcp = [new() { Server = "db", Tools = new Dictionary<string, IReadOnlyList<string>> { ["schedule"] = ["query"] } }];
        var runs = Path.Combine(_temp, "ws", "schedule-runs");

        await new ScheduledPromptRunner(store, agent, Repo, runs, [], projectMcp: mcp, dataFolder: Project).RunAsync(store.Get("s")!, false, default);

        var request = agent.Request!;
        Assert.Equal(expected, request.McpServers?["db"].Command);
        Assert.Equal(expected is not null, request.RoleConfig.AllowedTools.Contains("mcp__db"));
        var record = Assert.Single(Directory.GetFiles(runs, ProjectMcpAccess.FileName, SearchOption.AllDirectories));
        Assert.Contains(expected is null ? "problems" : "\"source\": \"project\"", File.ReadAllText(record), StringComparison.Ordinal);
        if (expected is null)
        {
            Assert.Contains("left out", File.ReadAllText(Assert.Single(Directory.GetFiles(runs, "run.log", SearchOption.AllDirectories))), StringComparison.Ordinal);
        }
    }

    private sealed class Recorder : IAgentRunner
    {
        public AgentRunRequest? Request { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new AgentRunResult(true, "Hello.", null, 1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null, 0m));
        }
    }
}
