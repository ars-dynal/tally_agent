using TallyAgent.Core.Sync;
using Xunit;

namespace TallyAgent.Core.Tests;

/// <summary>2.6.0: the nightly whole-year re-read starts the year again after every complete pass.</summary>
public class FullYearRefreshPlannerTests
{
    private static readonly DateOnly Fy = new(2026, 4, 1);

    [Fact]
    public void First_night_reads_the_whole_year_up_to_the_lookback()
    {
        var r = FullYearRefreshPlanner.Tonight(Fy, new DateOnly(2026, 11, 27), null, false, 400);
        Assert.Equal((Fy, new DateOnly(2026, 11, 27)), r);
    }

    [Fact]
    public void The_night_after_a_complete_pass_starts_the_year_again()
    {
        // The defect: last night's pass ended on 26 Nov (complete); tonight the
        // range ends on 27 Nov, and 2.5.1 read 27 Nov alone, every night.
        var r = FullYearRefreshPlanner.Tonight(Fy, new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 26), true, 400);
        Assert.Equal((Fy, new DateOnly(2026, 11, 27)), r);
    }

    [Fact]
    public void A_pass_that_stopped_early_resumes_from_the_next_day()
    {
        var r = FullYearRefreshPlanner.Tonight(Fy, new DateOnly(2026, 11, 27), new DateOnly(2026, 7, 14), false, 400);
        Assert.Equal((new DateOnly(2026, 7, 15), new DateOnly(2026, 11, 27)), r);
    }

    [Fact]
    public void Max_days_limits_one_night_and_the_next_night_carries_on()
    {
        var first = FullYearRefreshPlanner.Tonight(Fy, new DateOnly(2026, 11, 27), null, false, 60);
        Assert.Equal((Fy, new DateOnly(2026, 5, 30)), first);
        var second = FullYearRefreshPlanner.Tonight(Fy, new DateOnly(2026, 11, 28), new DateOnly(2026, 5, 30), false, 60);
        Assert.Equal((new DateOnly(2026, 5, 31), new DateOnly(2026, 7, 29)), second);
    }

    [Fact]
    public void A_frontier_from_last_financial_year_is_ignored()
    {
        var fy27 = new DateOnly(2027, 4, 1);
        var r = FullYearRefreshPlanner.Tonight(fy27, new DateOnly(2027, 5, 20), new DateOnly(2027, 2, 27), false, 400);
        Assert.Equal((fy27, new DateOnly(2027, 5, 20)), r);
    }

    [Fact]
    public void Nothing_to_do_while_the_lookback_covers_the_year()
    {
        Assert.Null(FullYearRefreshPlanner.Tonight(Fy, new DateOnly(2026, 3, 25), null, false, 400));
    }
}
