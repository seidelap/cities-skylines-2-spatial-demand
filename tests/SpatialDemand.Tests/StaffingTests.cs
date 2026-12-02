using System;
using SpatialDemand.Core;

internal static class StaffingTests
{
    private static void Near(double expected, double actual, double tolerance = 1e-9)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    public static void Run(Action<string, Action> test)
    {
        test("with workers to spare every job fills", () =>
        {
            var r = Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 4, 3, 2, 1, 0 }, Pool = new double[] { 50, 50, 50, 50, 50 },
                CompetingJobs = new double[] { 10, 10, 10, 10, 10 },
            });
            Near(10, r.Total);
            Near(4, r.At(0)); Near(1, r.At(3));
            Near(0, r.CommuterTotal);
        });

        test("a shortage is shared with free jobs elsewhere", () =>
        {
            var r = Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 10, 0, 0, 0, 0 }, Pool = new double[] { 8, 0, 0, 0, 0 },
                CompetingJobs = new double[] { 30, 0, 0, 0, 0 },
            });
            Near(2, r.At(0)); // 8 workers, 40 jobs, 10 of them here
        });

        test("a more reachable site draws more of a short pool", () =>
        {
            StaffingResult At(double reach) => Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 10, 0, 0, 0, 0 }, Pool = new double[] { 8, 0, 0, 0, 0 },
                CompetingJobs = new double[] { 30, 0, 0, 0, 0 }, Reach = new[] { reach, 1, 1, 1, 1 },
            });
            Assert.True(At(2).Total > At(1).Total);
            Assert.True(At(0.5).Total < At(1).Total);
            Near(0, At(0).Total);
        });

        test("reach does not leave jobs empty while workers are left over", () =>
        {
            var r = Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 10, 0, 0, 0, 0 }, Pool = new double[] { 100, 0, 0, 0, 0 },
                CompetingJobs = new double[] { 30, 0, 0, 0, 0 }, Reach = new[] { 0.1, 1, 1, 1, 1 },
            });
            Near(10, r.Total);
        });

        test("educated workers nobody needs higher up take lower jobs", () =>
        {
            var r = Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 5, 0, 0, 0, 0 }, Pool = new double[] { 0, 0, 0, 0, 5 },
            });
            Near(5, r.At(0));
        });

        test("workers cannot take jobs above their education", () =>
        {
            var r = Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 0, 0, 0, 0, 5 }, Pool = new double[] { 100, 100, 0, 0, 0 },
            });
            Near(0, r.Total);
        });

        test("commuters fill only the top three levels, within the room the game allows", () =>
        {
            var r = Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 5, 5, 5, 5, 5 }, CommuterRoom = 12,
            });
            Near(0, r.At(0)); Near(0, r.At(1));
            Near(5, r.At(4)); Near(5, r.At(3)); Near(2, r.At(2));
            Near(12, r.CommuterTotal);
        });

        test("commuters are shared with unfilled jobs elsewhere", () =>
        {
            var r = Staffing.Fill(new StaffingInputs
            {
                Jobs = new[] { 0, 0, 0, 0, 10 }, CompetingJobs = new double[] { 0, 0, 0, 0, 30 }, CommuterRoom = 20,
            });
            Near(5, r.At(4)); // 20 arrive for 40 unfilled jobs, a quarter of them here
        });

        test("no jobs, no staff", () =>
            Near(0, Staffing.Fill(new StaffingInputs { Pool = new double[] { 9, 9, 9, 9, 9 }, CommuterRoom = 9 }).Total));

        test("the wage bill follows staff and wage by level", () =>
        {
            var r = Staffing.Fill(new StaffingInputs { Jobs = new[] { 2, 0, 0, 0, 1 }, Pool = new double[] { 10, 0, 0, 0, 10 } });
            Near(2 * 100 + 1 * 500, Staffing.WageBill(r, new[] { 100, 200, 300, 400, 500 }));
        });
    }
}
