using System.Text;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

public sealed partial class GateFactsCollector
{
    private static TrxCounts ReadCounts(string results, DateTime started, StringBuilder log)
    {
        try
        {
            var counts = TrxTestCounts.Read(results, started);
            log.AppendLine(counts.Found
                ? $"-> TRX: {counts.Files} file(s), {counts.Total} tests, {counts.Skipped} skipped, {counts.Failed} failed"
                : "-> TRX: no result files, so the tests could not be counted");
            return counts;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log.AppendLine($"-> TRX could not be read, so the tests could not be counted: {ex.Message}");
            return TrxCounts.None;
        }
    }
}
