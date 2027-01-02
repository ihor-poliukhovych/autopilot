using Xunit.Abstractions;
using Xunit.Sdk;

namespace Autopilot.TestSupport;

/// <summary>
/// The xunit framework with one addition: it deletes the temp folder of the test host after the last test. The test
/// runner kills a host shortly after its run, often before exit handlers have finished, but it waits for this call.
/// Every test assembly names this class in an attribute that <c>tests/Directory.Build.targets</c> adds.
/// </summary>
public sealed class TestHostFramework : XunitTestFramework, ITestFramework
{
    private int _disposed;

    public TestHostFramework(IMessageSink messageSink)
        : base(messageSink) => TestTempRoot.Enter();

    void IDisposable.Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Dispose();
        TestTempRoot.Leave();
    }
}
