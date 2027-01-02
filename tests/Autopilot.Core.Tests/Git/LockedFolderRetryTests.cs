using Autopilot.Core.Evals;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Git;

public sealed class LockedFolderRetryTests
{
    private static LockedFolderRetry Policy(List<string> events, int attempts = 4) => new()
    {
        Attempts = attempts,
        Delay = (attempt, _) =>
        {
            events.Add("delay" + attempt);
            return Task.CompletedTask;
        },
        ShutdownBuildServers = (_, _) =>
        {
            events.Add("shutdown");
            return Task.CompletedTask;
        },
    };

    [Fact]
    public async Task A_lock_that_lets_go_is_retried_after_one_build_server_shutdown()
    {
        var events = new List<string>();
        var calls = 0;

        await Policy(events).RunAsync("wt", "repo", () =>
        {
            calls++;
            return calls < 3 ? throw new IOException("being used by another process") : Task.CompletedTask;
        });

        Assert.Equal(3, calls);
        Assert.Equal(["shutdown", "delay1", "delay2"], events);
    }

    [Fact]
    public async Task A_lock_that_stays_becomes_a_host_failure_not_a_task_failure()
    {
        var events = new List<string>();
        var calls = 0;

        var ex = await Assert.ThrowsAsync<LockedFolderException>(() => Policy(events).RunAsync("wt", "repo", () =>
        {
            calls++;
            throw new UnauthorizedAccessException("Access to the path 'X.dll' is denied.");
        }));

        Assert.Equal(4, calls);
        Assert.NotNull(InfrastructureErrors.Classify(ex.Message));
        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
    }

    [Fact]
    public async Task A_refusal_for_lack_of_rights_starts_no_shutdown_and_no_wait_when_only_held_files_count()
    {
        var events = new List<string>();
        var calls = 0;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Policy(events).RunAsync("wt", "repo", () =>
        {
            calls++;
            throw new UnauthorizedAccessException("denied");
        }, isLock: ex => LockedFolderRetry.IsHeldFile(ex, windows: false)));

        Assert.Equal(1, calls);
        Assert.Empty(events);

        await Policy(events).RunAsync("wt", "repo", () => ++calls < 3 ? throw new IOException("being used by another process") : Task.CompletedTask, isLock: ex => LockedFolderRetry.IsHeldFile(ex, windows: false));

        Assert.Equal(["shutdown", "delay1"], events);
    }

    [Fact]
    public async Task On_Windows_a_refusal_is_retried_because_a_file_in_use_gives_the_same_error()
    {
        const string Denied = "error: unable to unlink old 'a.dll': Permission denied";
        var events = new List<string>();
        var calls = 0;

        await Policy(events).RunAsync("wt", "repo", () => ++calls < 2 ? throw new UnauthorizedAccessException("a loaded DLL") : Task.CompletedTask,
            isLock: ex => LockedFolderRetry.IsHeldFile(ex, windows: true));

        Assert.Equal(["shutdown", "delay1"], events);
        Assert.True(LockedFolderRetry.LooksHeld(Denied, windows: true));
        Assert.False(LockedFolderRetry.LooksHeld(Denied, windows: false));
        Assert.True(LockedFolderRetry.LooksHeld("error: unable to unlink old 'a.dll': Device or resource busy", windows: false));
        Assert.Equal(OperatingSystem.IsWindows(), LockedFolderRetry.LooksHeld(Denied));
        Assert.Equal(OperatingSystem.IsWindows(), LockedFolderRetry.IsHeldFile(new UnauthorizedAccessException()));
    }

    [Fact]
    public async Task Other_errors_are_not_retried()
    {
        var events = new List<string>();
        var calls = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Policy(events).RunAsync("wt", "repo", () =>
        {
            calls++;
            throw new InvalidOperationException("bug");
        }));

        Assert.Equal(1, calls);
        Assert.Empty(events);
    }

    [Fact]
    public async Task A_shutdown_that_fails_does_not_fail_the_operation()
    {
        var calls = 0;
        var policy = new LockedFolderRetry
        {
            Delay = (_, _) => Task.CompletedTask,
            ShutdownBuildServers = (_, _) => throw new InvalidOperationException("dotnet is missing"),
        };

        await policy.RunAsync("wt", "repo", () => ++calls < 2 ? throw new IOException("busy") : Task.CompletedTask);

        Assert.Equal(2, calls);
    }

    [Fact]
    public void The_bare_sharing_violation_text_is_an_infrastructure_error()
    {
        Assert.NotNull(InfrastructureErrors.Classify(
            @"The process cannot access the file '\?\C:\w\635\src\Autopilot.AzureDevOps' because it is being used by another process."));
    }

    [Fact]
    public void Git_output_about_a_file_it_could_not_remove_looks_locked()
    {
        Assert.True(LockedFolderRetry.LooksLocked("error: unable to unlink old 'a.dll': Permission denied"));
        Assert.False(LockedFolderRetry.LooksLocked("fatal: bad revision 'x'"));
    }
}
