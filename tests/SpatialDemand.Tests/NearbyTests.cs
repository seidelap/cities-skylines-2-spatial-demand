using System;
using SpatialDemand.Core;

internal static class NearbyTests
{
    private static SiteRecord Site(float x, float z, SiteUse use, int units, int occupied, int building = 0) =>
        new SiteRecord { X = x, Z = z, Use = use, Units = units, Occupied = occupied, UnderConstruction = building };

    private static void Near(double expected, double actual, double tolerance = 1e-9)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    public static void Run(Action<string, Action> test)
    {
        test("weight is 1 at the point, 0 at and beyond the radius", () =>
        {
            Near(1, Nearby.Weight(0, 500));
            Near(0, Nearby.Weight(500, 500));
            Near(0, Nearby.Weight(900, 500));
        });

        test("weight falls as distance grows", () =>
        {
            Assert.True(Nearby.Weight(100, 500) > Nearby.Weight(200, 500));
            Assert.True(Nearby.Weight(200, 500) > Nearby.Weight(400, 500));
            Assert.True(Nearby.Weight(400, 500) > 0);
        });

        test("a zero radius sees only the point itself", () =>
        {
            Near(1, Nearby.Weight(0, 0));
            Near(0, Nearby.Weight(1, 0));
        });

        test("a lone site at the point reports its own counts", () =>
        {
            var s = Nearby.Around(new[] { Site(10, 20, SiteUse.Residential, 8, 6, 2) }, SiteUse.Residential, 10, 20, 500);
            Near(8, s.Units); Near(6, s.Occupied); Near(2, s.UnderConstruction);
        });

        test("units under construction count as supply and dilute occupancy", () =>
        {
            var built = Nearby.Around(new[] { Site(0, 0, SiteUse.Residential, 10, 10) }, SiteUse.Residential, 0, 0, 500);
            var building = Nearby.Around(new[] { Site(0, 0, SiteUse.Residential, 10, 10, 10) }, SiteUse.Residential, 0, 0, 500);
            Near(0, built.Vacancy);
            Near(20, building.Supply);
            Near(0.5, building.Vacancy);
        });

        test("other uses and sites past the radius are ignored", () =>
        {
            var sites = new[]
            {
                Site(0, 0, SiteUse.Commercial, 1, 1),
                Site(0, 0, SiteUse.Residential, 50, 0),
                Site(600, 0, SiteUse.Commercial, 9, 0),
            };
            var s = Nearby.Around(sites, SiteUse.Commercial, 0, 0, 500);
            Near(1, s.Units); Near(0, s.Vacancy);
        });

        test("a nearer site counts for more", () =>
        {
            var sites = new[] { Site(100, 0, SiteUse.Commercial, 1, 1), Site(400, 0, SiteUse.Commercial, 1, 0) };
            var s = Nearby.Around(sites, SiteUse.Commercial, 0, 0, 500);
            Assert.True(s.Vacancy < 0.5, $"vacancy {s.Vacancy} should lean to the nearer, full site");
        });

        test("money is averaged per company, not summed", () =>
        {
            var sites = new[]
            {
                new SiteRecord { Use = SiteUse.Commercial, Units = 1, Occupied = 1, Companies = 1, Income = 1000, Rent = 100 },
                new SiteRecord { Use = SiteUse.Commercial, Units = 2, Occupied = 2, Companies = 2, Income = 4000, Rent = 600 },
            };
            var s = Nearby.Around(sites, SiteUse.Commercial, 0, 0, 500);
            Near(5000.0 / 3, s.PerCompany(s.Income));
            Near(700.0 / 3, s.PerCompany(s.Rent));
        });

        test("no supply and no companies give zeros, not NaN", () =>
        {
            var s = Nearby.Around(Array.Empty<SiteRecord>(), SiteUse.Office, 0, 0, 500);
            Near(0, s.Vacancy); Near(0, s.PerCompany(s.Income));
        });

        test("a point grid counts exactly as summing every point does", () =>
        {
            var random = new Random(7);
            var points = new (float x, float z)[400];
            var grid = new PointGrid(500);
            for (int i = 0; i < points.Length; i++)
            {
                points[i] = ((float)(random.NextDouble() * 6000 - 3000), (float)(random.NextDouble() * 6000 - 3000));
                grid.Add(points[i].x, points[i].z);
            }
            Assert.Equal(400, grid.Count);
            foreach (double radius in new[] { 500.0, 120.0, 1300.0 })
                for (int q = 0; q < 25; q++)
                {
                    float x = (float)(random.NextDouble() * 7000 - 3500), z = (float)(random.NextDouble() * 7000 - 3500);
                    double direct = 0;
                    foreach (var p in points)
                        direct += Nearby.Weight(Math.Sqrt((p.x - x) * (double)(p.x - x) + (p.z - z) * (double)(p.z - z)), radius);
                    Near(direct, grid.WeightedCount(x, z, radius), 1e-6);
                }
        });

        test("a point grid with a zero radius counts only points at the place", () =>
        {
            var grid = new PointGrid(500);
            grid.Add(10, 10); grid.Add(10, 10); grid.Add(11, 10);
            Near(2, grid.WeightedCount(10, 10, 0));
            Near(0, new PointGrid(500).WeightedCount(0, 0, 500));
        });

        test("vacancy never goes negative when tenants exceed recorded space", () =>
        {
            var s = Nearby.Around(new[] { Site(0, 0, SiteUse.Residential, 2, 3) }, SiteUse.Residential, 0, 0, 500);
            Near(0, s.Vacancy);
        });
    }
}
