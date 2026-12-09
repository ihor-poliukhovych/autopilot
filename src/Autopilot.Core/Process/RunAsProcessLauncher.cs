using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;

namespace Autopilot.Core.Process;

/// <summary>
/// Runs the gate's build and test commands as another Windows account (<c>sandbox.runAs</c>). The password comes
/// from <see cref="ICredentialStore"/> under <c>autopilot-sandbox/&lt;account&gt;</c> and goes only into the process
/// start request: never into the environment, a file, a log or an error message.
/// </summary>
public sealed class RunAsProcessLauncher(string account, ICredentialStore credentials) : IProcessLauncher
{
    /// <summary>
    /// Variables that point into the person's own profile. They are dropped, so the other account is not sent to
    /// folders it cannot use; its profile is loaded by Windows instead.
    /// </summary>
    public static IReadOnlyList<string> PersonalNames { get; } =
        ["USERPROFILE", "HOME", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "USERNAME"];

    public string Account { get; } = !string.IsNullOrWhiteSpace(account) ? account : throw new ArgumentException("An account name is required.", nameof(account));

    public async Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var target = SandboxCredential.TargetFor(Account);
        var password = credentials.Read(target);
        if (string.IsNullOrEmpty(password))
        {
            var message = $"sandbox.runAs is \"{Account}\" but no credential \"{target}\" is stored. Add it in Windows Credential Manager (cmdkey /generic:{target} /user:{Account} /pass:<password>).";
            return new ProcessResult(-1, string.Empty, message, message, false, TimeSpan.Zero);
        }

        if (!OperatingSystem.IsWindows())
        {
            var unsupported = $"sandbox.runAs (\"{Account}\") needs Windows; remove it on this machine.";
            return new ProcessResult(-1, string.Empty, unsupported, unsupported, false, TimeSpan.Zero);
        }

        var startInfo = CreateStartInfo(launch);
        ApplyAccount(startInfo, Account, password);
        return await ProcessRunner.RunAsync(startInfo, launch.Timeout, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The start info without credentials: the shell, and an environment of the allow-list plus the gate's own
    /// variables, minus the person's profile variables. Never holds ANTHROPIC_ or AUTOPILOT_ names.
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(ShellLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        var startInfo = ShellRunner.CreateStartInfo(launch.CommandLine, launch.WorkingDirectory);
        ChildEnvironment.Apply(startInfo.Environment, launch.PassEnvironment);
        foreach (var (key, value) in launch.Environment ?? new Dictionary<string, string?>())
        {
            if (value is null || ChildEnvironment.IsNeverPassed(key))
            {
                startInfo.Environment.Remove(key);
            }
            else
            {
                startInfo.Environment[key] = value;
            }
        }

        foreach (var name in startInfo.Environment.Keys.Where(k => PersonalNames.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList())
        {
            startInfo.Environment.Remove(name);
        }

        return startInfo;
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyAccount(ProcessStartInfo startInfo, string account, string password)
    {
        string? domain = account.Contains('@') ? null : ".";
        var user = account;
        var slash = account.IndexOf('\\');
        if (slash > 0)
        {
            domain = account[..slash];
            user = account[(slash + 1)..];
        }

        startInfo.UserName = user;
        startInfo.Domain = domain;
        var secure = new SecureString();
        foreach (var c in password)
        {
            secure.AppendChar(c);
        }

        secure.MakeReadOnly();
        startInfo.Password = secure;
        startInfo.LoadUserProfile = true;
    }
}
