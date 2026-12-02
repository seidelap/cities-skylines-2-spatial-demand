using System;
using SpatialDemand.Core;

internal static class FollowUpTests
{
    private static void Near(double expected, double actual, double tolerance = 1e-9)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    public static void Run(Action<string, Action> test)
    {
        test("entry picks the best evidenced positive type", () =>
        {
            Assert.Equal(2, CompanyEntry.Best(new[] { (5.0, true), (50.0, false), (9.0, true), (-1.0, true) }));
            Assert.Equal(-1, CompanyEntry.Best(new[] { (-3.0, true), (8.0, false) }));
        });
        test("entry waits until a site has been empty long enough", () =>
        {
            Assert.True(!CompanyEntry.VacantLongEnough(100, 50, 100));
            Assert.True(CompanyEntry.VacantLongEnough(150, 50, 100));
            Assert.True(CompanyEntry.VacantLongEnough(10, uint.MaxValue - 100, 100)); // frame counter wrap
        });

        var trade = new TradeDepthRules { Depth = 0.4, HalfVolume = 1000 };
        test("imports raise the import surcharge, not the export one", () =>
        {
            var (imp, exp) = TradeDepth.Surcharges(-1000, 50, trade);
            Near(10, imp); Near(0, exp);
        });
        test("exports raise the export surcharge", () =>
        {
            var (imp, exp) = TradeDepth.Surcharges(3000, 10, trade);
            Near(0, imp); Near(3, exp);
        });
        test("the surcharge saturates below the depth", () =>
            Assert.True(TradeDepth.Surcharges(1e9, 100, trade).exportSurcharge < 40.0001));
        test("net importers get a price above one, net exporters below", () =>
        {
            Assert.True(TradeDepth.Target(-5000, trade) > 1);
            Assert.True(TradeDepth.Target(5000, trade) < 1);
            Near(1, TradeDepth.Target(0, trade));
        });
        test("prices drift toward their target in bounded steps", () =>
        {
            Near(1.01, TradeDepth.Approach(1, 1.3, 0.01));
            Near(0.995, TradeDepth.Approach(1, 0.995, 0.01));
        });
        test("no trade, no surcharge", () => Near(0, TradeDepth.Surcharges(0, 100, trade).exportSurcharge));

        var wage = new WageRules { Step = 0.05, Min = -0.1, Max = 0.2, Slack = 2 };
        test("unfilled jobs with few people nearby raise pay", () =>
        {
            var r = LocalWage.Step(0, 4, 1, wage);
            Near(0.05, r.premium); Assert.Equal(WageStep.Up, r.step);
        });
        test("many unemployed nearby lower pay", () =>
        {
            var r = LocalWage.Step(0, 1, 10, wage);
            Near(-0.05, r.premium); Assert.Equal(WageStep.Down, r.step);
        });
        test("a balanced workplace holds its pay", () =>
            Assert.Equal(WageStep.Hold, LocalWage.Step(0.1, 2, 3, wage).step));
        test("pay stays within its bounds", () =>
        {
            Near(0.2, LocalWage.Step(0.19, 5, 0, wage).premium);
            Near(-0.1, LocalWage.Step(-0.08, 0, 50, wage).premium);
        });
        test("the daily premium follows the citywide wage", () =>
        {
            Assert.Equal(150, LocalWage.DailyAmount(1000, 0.15));
            Assert.Equal(-50, LocalWage.DailyAmount(1000, -0.05));
        });
    }
}
