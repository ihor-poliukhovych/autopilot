namespace Autopilot.Core.Evals;

/// <summary>
/// How much a pass rate can move by chance: the 95% Wilson score interval of the passes over the graded
/// runs, and how many runs it takes to bring the band to plus or minus 10 points. The runs of one case are
/// treated as independent draws, so the band is a floor: cases that differ in difficulty make it wider.
/// </summary>
public sealed record EvalNoiseBand(int Runs, int Passes, double Rate, double Low, double High, int RunsNeededForTenPoints)
{
    /// <summary>The confidence level of <see cref="Low"/> and <see cref="High"/>.</summary>
    public const double Confidence = 0.95;

    /// <summary>The half width the run count is worked out for, in share of runs (10 points).</summary>
    public const double TargetHalfWidth = 0.10;

    private const double Z = 1.959964;

    /// <summary>Null when there is no graded run.</summary>
    public static EvalNoiseBand? Create(int passes, int runs)
    {
        if (runs <= 0 || passes < 0 || passes > runs)
        {
            return null;
        }

        var n = (double)runs;
        var p = passes / n;
        var z2 = Z * Z;
        var denominator = 1 + (z2 / n);
        var centre = (p + (z2 / (2 * n))) / denominator;
        var half = Z * Math.Sqrt((p * (1 - p) / n) + (z2 / (4 * n * n))) / denominator;

        // The shrunk rate is never 0 or 1, so a clean sweep still asks for more than a handful of runs.
        var shrunk = (passes + (z2 / 2)) / (n + z2);
        var needed = (int)Math.Ceiling(z2 * shrunk * (1 - shrunk) / (TargetHalfWidth * TargetHalfWidth));
        return new EvalNoiseBand(runs, passes, p, Math.Max(0, centre - half), Math.Min(1, centre + half), needed);
    }
}
