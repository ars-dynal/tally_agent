namespace TallyAgent.Core.Sync;

/// <summary>
/// WHICH DAYS THE NIGHTLY WHOLE-YEAR RE-READ COVERS TONIGHT (2.6.0). Pure, so it
/// is tested without Tally.
///
/// The step re-reads every day of the financial year the daily lookback no
/// longer reaches (<c>start</c> .. <c>end</c>, where <c>end</c> is the day before
/// the lookback begins). It works through that range in order, at most
/// <c>maxDays</c> a night, and remembers how far it got (the frontier).
///
/// THE 2.5.1 DEFECT THIS REPLACES. The step resumed from the frontier whenever
/// the frontier was before <c>end</c>. But <c>end</c> moves forward one day every
/// night, so the night after a COMPLETE pass the frontier was again "before
/// end" by exactly one day: the step read that single day, called it done, and
/// never started the year again. From 20 Nov 2026 nothing older than the
/// lookback was re-read; two purchase bills dated 11-Oct-2026 entered in late
/// December never reached the cloud, and a bill allocation changed on an
/// 18-Nov-2026 payment was missed the same way.
///
/// THE RULE. A pass that reached <c>end</c> is complete, and the next night
/// starts a new pass from <c>start</c>. A pass that stopped early resumes from
/// the day after its frontier.
/// </summary>
public static class FullYearRefreshPlanner
{
    /// <summary>The days to read tonight, or null when the lookback already
    /// covers the whole year.</summary>
    public static (DateOnly From, DateOnly To)? Tonight(
        DateOnly start, DateOnly end, DateOnly? frontier, bool frontierComplete, int maxDays)
    {
        if (end < start) return null;
        var from = start;
        if (!frontierComplete && frontier is { } done && done >= start && done < end)
            from = done.AddDays(1);
        var to = from.AddDays(Math.Max(1, maxDays) - 1);
        if (to > end) to = end;
        return (from, to);
    }
}
