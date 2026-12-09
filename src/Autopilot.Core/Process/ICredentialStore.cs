using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Autopilot.Core.Process;

/// <summary>Reads a stored secret by target name. The password is never logged, written to disk or put in a message.</summary>
public interface ICredentialStore
{
    /// <summary>The stored secret for <paramref name="target"/>, or null when there is none (or no store on this platform).</summary>
    string? Read(string target);

    /// <summary>Why <see cref="Read"/> can give nothing on this machine, for doctor. Null when the store is available.</summary>
    string? UnavailableReason { get; }
}

/// <summary>Names the credential the run-as launcher reads.</summary>
public static class SandboxCredential
{
    public const string TargetPrefix = "autopilot-sandbox/";

    public static string TargetFor(string account) => TargetPrefix + account;
}

/// <summary>
/// Windows Credential Manager, generic credentials (<c>advapi32 CredRead</c>). Other platforms have no store and
/// always answer "not found".
/// </summary>
public sealed class CredentialStore : ICredentialStore
{
    public string? UnavailableReason =>
        OperatingSystem.IsWindows() ? null : "Windows Credential Manager exists only on Windows";

    public string? Read(string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        return OperatingSystem.IsWindows() ? WindowsRead(target) : null;
    }

    [SupportedOSPlatform("windows")]
    private static string? WindowsRead(string target)
    {
        const int GenericType = 1;
        if (!CredRead(target, GenericType, 0, out var pointer))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
            {
                return null;
            }

            // Credential Manager stores a password as UTF-16 text.
            return Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int reservedFlag, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr buffer);
}
