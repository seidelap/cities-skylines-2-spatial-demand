using System;
using System.Collections.Generic;

namespace SpatialDemand.Core
{
    // What a site is used for. Offices are kept apart from industry because their
    // products are weightless and so are tied to a place in a different way.
    public enum SiteUse { Residential, Commercial, Industrial, Office }

    // What stands on one street segment for one use: how much space there is, how much
    // of it is taken, how much is still being built, and what the companies there
    // earned and spent. Money figures are sums over the companies counted in
    // Companies, as the game records them (roughly per month).
    public struct SiteRecord
    {
        public float X, Z;
        public SiteUse Use;
        public int Units;
        public int Occupied;
        public int UnderConstruction;
        public int Companies;
        public double Customers, Income, BuyingCost, Wages, Rent;
    }

    // A distance-weighted view of the sites of one use around a point. Space and
    // tenants are weighted sums, so a lone site at the point reports exactly its own
    // counts. Money is a weighted average per company.
    public struct NearbySummary
    {
        public double Units, Occupied, UnderConstruction, Companies;
        public double Customers, Income, BuyingCost, Wages, Rent;

        // Space that is or soon will be on offer: units under construction are supply.
        public double Supply => Units + UnderConstruction;

        // Share of supply nobody has taken. Zero where there is no supply at all.
        public double Vacancy => Supply > 0 ? Math.Max(0, 1 - Occupied / Supply) : 0;

        public double PerCompany(double total) => Companies > 0 ? total / Companies : 0;
    }

    public static class Nearby
    {
        // Weight of a site at a given distance: 1 at the point, falling smoothly to 0
        // at the radius and beyond.
        public static double Weight(double distance, double radius)
        {
            if (double.IsNaN(distance)) return 0;
            if (distance <= 0) return 1;
            if (!(radius > 0) || distance >= radius) return 0;
            double r = distance / radius;
            double s = 1 - r * r;
            return s * s;
        }

        public static NearbySummary Around(IEnumerable<SiteRecord> sites, SiteUse use, float x, float z, float radius)
        {
            var summary = new NearbySummary();
            foreach (var site in sites)
            {
                if (site.Use != use) continue;
                double dx = site.X - x, dz = site.Z - z;
                double w = Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                if (w <= 0) continue;
                summary.Units += w * site.Units;
                summary.Occupied += w * site.Occupied;
                summary.UnderConstruction += w * site.UnderConstruction;
                summary.Companies += w * site.Companies;
                summary.Customers += w * site.Customers;
                summary.Income += w * site.Income;
                summary.BuyingCost += w * site.BuyingCost;
                summary.Wages += w * site.Wages;
                summary.Rent += w * site.Rent;
            }
            return summary;
        }
    }
}
