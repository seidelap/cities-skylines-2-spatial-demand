using System;
using SpatialDemand.Core;

internal static class ExitAndJobTests
{
    private static void Near(double expected, double actual, double tolerance = 1e-6)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    public static void Run(Action<string, Action> test)
    {
        test("a best fit keeps a year of its expected profit as its limit", () =>
            Near(-12 * 50000, CompanyExit.Limit(50000, 0, 50000)));
        test("a year of actual profit counts where it is more than expected", () =>
            Near(-900000, CompanyExit.Limit(10000, 900000, 0)));
        test("a poor fit keeps a small share", () =>
            // own 5,000 a day against 50,000 for the best type: fit 0.1, a year 60,000.
            Near(-6000, CompanyExit.Limit(5000, 0, 50000)));
        test("unprofitable, not recently profitable: no buffer at all", () =>
            Near(0, CompanyExit.Limit(-2000, -50000, 80000)));
        test("where nothing makes money, there is no buffer either", () =>
            Near(0, CompanyExit.Limit(-100, 0, -50)));
        test("two near-equal types get near-equal limits", () =>
        {
            double a = CompanyExit.Limit(49000, 0, 50000), b = CompanyExit.Limit(50000, 0, 49000);
            Assert.True(Math.Abs(a - b) / Math.Abs(b) < 0.05);
        });
        test("fit is 1 where the best is no better", () =>
        {
            Near(1, CompanyExit.Fit(10, 5));
            Near(1, CompanyExit.Fit(10, double.NaN));
            Near(0.25, CompanyExit.Fit(5, 20));
        });
        test("the rolling year starts at the first day and moves toward new days", () =>
        {
            Near(120, CompanyExit.Roll(double.NaN, 10, 0, true));
            double y = CompanyExit.Roll(120, 0, 12, false);
            Near(120 * Math.Exp(-1), y);
            Near(120, CompanyExit.Roll(120, 10, 3, false));
        });
        test("below the limit long enough, across a frame counter wrap", () =>
        {
            Assert.True(!CompanyExit.BelowLongEnough(100, 50, 65536));
            Assert.True(CompanyExit.BelowLongEnough(10, uint.MaxValue - 70000, 65536));
        });

        test("the game's commute time in hours", () =>
            // 4,369 units = 60 x 4,369 frames = one day x 1 / 1 ... a full day is 262,144 / 60.
            Near(24, JobChoice.CommuteHours(262144.0 / 60.0)));
        test("income tax only above the minimum earnings", () =>
        {
            Near(1000, JobChoice.NetWage(1000, 1200, 10));
            Near(1900, JobChoice.NetWage(2000, 1000, 10));
        });
        test("commuting costs its time at a share of hourly pay", () =>
        {
            var o = new JobOption { NetPay = 1000, CommuteHours = 1, HourlyPay = 100 };
            // One hour each way at 100 an hour, half valued, doubled at the comfort limit.
            Near(200, JobChoice.CommuteCost(o, 0.5));
            Near((500 + 1000 - 300 - 200) / 2.0, JobChoice.Spare(o, 500, 300, 2, 0.5));
            // Five hours costs 30 hours' worth, not 5.
            Near(0.5 * 2 * 5 * 6 * 100, JobChoice.CommuteCost(new JobOption { CommuteHours = 5, HourlyPay = 100 }, 0.5));
        });
        test("payout smoothing forgets over about a day", () =>
        {
            Near(800, JobChoice.Smooth(double.NaN, 800, 0, true));
            Near(100 * Math.Exp(-1), JobChoice.Smooth(100, 0, 1, false));
        });
        test("looks every few days, and not for a year after a change", () =>
        {
            const uint day = 262144;
            Assert.True(JobChoice.Within(2 * day, 0, JobChoice.CheckDays, day));
            Assert.True(!JobChoice.Within(3 * day, 0, JobChoice.CheckDays, day));
            Assert.True(JobChoice.Within(11 * day, 0, JobChoice.CooldownDays, day));
            Assert.True(!JobChoice.Within(12 * day, 0, JobChoice.CooldownDays, day));
            Assert.True(JobChoice.Within(100, uint.MaxValue - 100, 1, day));
        });
        test("rush hour is the two hours before the day shift starts", () =>
        {
            double start = 9.0 / 24;
            Assert.True(JobChoice.RushHour(8.0 / 24, start));
            Assert.True(JobChoice.RushHour(start, start));
            Assert.True(!JobChoice.RushHour(6.5 / 24, start));
            Assert.True(!JobChoice.RushHour(9.5 / 24, start));
            // A start just after midnight: the window runs back into the evening before.
            Assert.True(JobChoice.RushHour(23.5 / 24, 1.0 / 24));
        });
        test("via points are chosen by the routes they add, and coverage counted", () =>
        {
            var routes = new System.Collections.Generic.List<System.Collections.Generic.ICollection<int>>
            {
                new[] { 1, 2 }, new[] { 2, 3 }, new[] { 2 }, new[] { 4 }, new[] { 4, 1 }, new int[0],
            };
            var chosen = ViaChoice.Cover(routes, 8);
            Assert.Equal(2, chosen.Count);
            Assert.Equal(2, chosen[0]);
            Assert.Equal(4, chosen[1]);
            Near(0.5, ViaChoice.Covered(routes, chosen, 1));
            Near(5.0 / 6, ViaChoice.Covered(routes, chosen, 2));
            Near(2, ViaChoice.Percentile(new[] { 3.0, 1, 2 }, 0.5));
            Near(3, ViaChoice.Percentile(new[] { 3.0, 1, 2 }, 0.9));
        });
        test("landmarks bound a trip from below", () =>
        {
            // Landmark 0: 10 to a, 25 to b, so a to b is at least 15.
            Near(15, ViaChoice.LowerBound(new[] { 10.0 }, new[] { 25.0 }, new[] { 12.0 }, new[] { 20.0 }));
            // From a to landmark 1 costs 40, from b only 5: a to b is at least 35.
            Near(35, ViaChoice.LowerBound(new[] { 10.0, 0 }, new[] { 25.0, 0 }, new[] { 12.0, 40 }, new[] { 20.0, 5 }));
            Near(0, ViaChoice.LowerBound(new[] { double.NaN }, new[] { 3.0 }, new[] { 1.0 }, new[] { 9.0 }));
        });
        test("pruning searches only what could still win, and finds the best", () =>
        {
            var exact = new[] { 10.0, 12, 30, 50, 9 };
            var low = new[] { 8.0, 11, 25, 45, 8.5 };
            var high = new[] { 11.0, 14, 33, 60, 15 };
            var (searched, found) = ViaChoice.Prune(low, high, exact, 0);
            Assert.Equal(4, found);
            // Lower bounds 8, 8.5 and then 11 against a best of 9 or less: two searched.
            Assert.Equal(2, searched);
            var (searched2, found2) = ViaChoice.Prune(low, high, exact, 0, new[] { 3 });
            Assert.Equal(4, found2);
            Assert.Equal(3, searched2);
        });
        test("the benefit counts only for the days left of it", () =>
        {
            Near(800, JobChoice.AverageBenefit(800, 20, 12));
            Near(200, JobChoice.AverageBenefit(800, 3, 12));
            Near(0, JobChoice.AverageBenefit(800, -1, 12));
        });
        test("changing jobs takes the same reluctance as moving home", () =>
            Near(2, JobChoice.SwitchPenalty(new HomeValuation())));
        test("choose the best, but stay unless it beats the current by the reluctance", () =>
        {
            Assert.Equal(2, JobChoice.Choose(new[] { 5.0, 6.0, 9.0 }, 0, 1));
            Assert.Equal(0, JobChoice.Choose(new[] { 5.0, 5.5, 5.9 }, 0, 1));
            Assert.Equal(1, JobChoice.Choose(new[] { double.NaN, 3.0 }, -1, 1));
        });
        test("the score to beat is the current one's with the reluctance, or the best other one's", () =>
        {
            Near(6, JobChoice.Threshold(new[] { 5.0, 4.0 }, 0, 1));
            Near(7, JobChoice.Threshold(new[] { 5.0, 7.0 }, 0, 1));
            Near(3, JobChoice.Threshold(new[] { double.NaN, 3.0 }, -1, 1));
        });
        test("the fastest speed by distance: 200 km/h until enough trips, then the top seen at that distance or less", () =>
        {
            var curve = new SpeedCurve();
            Near(36, curve.FloorUnits(2000));
            for (int i = 0; i < SpeedCurve.MinTrips; i++) curve.Add(1000, 100);   // 10 m/s at 1 km
            curve.Add(5100, 300);                                                 // 17 m/s at 5.1 km
            Near(SpeedCurve.Fallback, curve.Speed(900));                          // nothing seen that short
            Near(10 * SpeedCurve.Margin, curve.Speed(1000));
            Near(10 * SpeedCurve.Margin, curve.Speed(5099));
            Near(17 * SpeedCurve.Margin, curve.Speed(5100));
            Near(17 * SpeedCurve.Margin, curve.Speed(20000));
            Assert.Equal(2, curve.Steps);
            // A slower longer trip adds no step; a faster shorter one replaces the longer
            // steps it beats.
            curve.Add(8000, 1000);
            Assert.Equal(2, curve.Steps);
            curve.Add(2100, 70);
            Near(10 * SpeedCurve.Margin, curve.Speed(2000));
            Near(30 * SpeedCurve.Margin, curve.Speed(2100));
            Near(30 * SpeedCurve.Margin, curve.Speed(20000));
            Assert.Equal(2, curve.Steps);
            curve.Add(1000, 0.1);
            Near(SpeedCurve.Fallback, curve.Speed(1000));
            Assert.Equal(1, curve.Steps);
            Assert.Equal(1, (int)curve.Faster);
        });
        test("the break-even commute is the longest that still beats the threshold", () =>
        {
            Func<double, double> score = u => 10 - u / 100;
            Assert.True(Math.Abs(JobChoice.BreakEven(score, 8, 0, 1000) - 200) <= 0.5);
            Assert.True(JobChoice.BreakEven(score, 8, 0, 1000) >= 200);
            Near(150, JobChoice.BreakEven(score, 5, 0, 150));
            Assert.True(double.IsNaN(JobChoice.BreakEven(score, 10, 0, 1000)));
        });
    }
}
