namespace Autopilot.TestSupport;

/// <summary>
/// A PATH and a current folder of the test's own until disposed. The PATH holds an empty entry, "." and <see cref="Bin"/>; the
/// current folder is <see cref="Here"/>. Both belong to the whole process, so a test that uses this is in the
/// <see cref="ProcessStateCollection"/>.
/// </summary>
public sealed class ProgramsOnPath : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string? _path = Environment.GetEnvironmentVariable("PATH");
    private readonly string _folder = Directory.GetCurrentDirectory();

    public ProgramsOnPath()
    {
        Directory.CreateDirectory(Bin);
        Directory.CreateDirectory(Here);
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, string.Empty, ".", Bin));
        Directory.SetCurrentDirectory(Here);
    }

    public string Bin => Path.Combine(_root, "bin");

    public string Here => Path.Combine(_root, "here");

    /// <summary>A folder that is neither on the PATH nor the current one.</summary>
    public string Elsewhere => Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;

    /// <summary>Writes a program that prints <paramref name="answer"/>, whatever its arguments are.</summary>
    public static string Write(string folder, string name, string answer, bool executable = true)
    {
        if (OperatingSystem.IsWindows())
        {
            var batch = Path.Combine(folder, name + ".cmd");
            File.WriteAllText(batch, "@echo " + answer + "\r\n");
            return batch;
        }

        var file = Path.Combine(folder, name);
        File.WriteAllText(file, "#!/bin/sh\necho " + answer + "\n");
        if (executable)
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return file;
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("PATH", _path);
        Directory.SetCurrentDirectory(_folder);
        Directory.Delete(_root, recursive: true);
    }
}
