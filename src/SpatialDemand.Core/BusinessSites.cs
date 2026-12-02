using System;
using System.Collections.Generic;

namespace SpatialDemand.Core
{
    // What one business type would earn and spend at one site, per game day, in the
    // game's own money units. Rent is the site's asking rent. Upkeep, fees and tax are
    // zero unless the quote follows the game's accounts.
    public struct SiteQuote
    {
        public double Revenue, InputCost, Wages, Rent;
        public double Upkeep, Fees, Tax;

        // Everything but rent: what the business could pay for the site and break even.
        public double Gross => Revenue - InputCost - Wages - Upkeep - Fees - Tax;
        public double Margin => Gross - Rent;
    }

    public static class Commerce
    {
        // Purchases a new shop could expect near a site. Demand is what is bought there
        // now, or what the people living nearby would buy at the city's rate, whichever
        // is larger: a street with no seller of a product still has residents who want
        // it. It is shared with the shops already selling it nearby and with shop space
        // still being built, which will take its share once open.
        public static double ExpectedCustomers(double nearbyCustomers, double nearbySellers, double nearbyHouseholds,
            double cityPurchasesPerHousehold, double competingSpaceUnderConstruction)
        {
            double demand = Math.Max(Math.Max(0, nearbyCustomers), Math.Max(0, nearbyHouseholds) * Math.Max(0, cityPurchasesPerHousehold));
            double sharers = Math.Max(0, nearbySellers) + Math.Max(0, competingSpaceUnderConstruction) + 1;
            return demand / sharers;
        }
    }

    public static class Industry
    {
        // Input cost delivered to a site: the type's usual input bill, raised by the
        // transport cost per unit that buyers of that input record near the site,
        // relative to the input's price.
        public static double DeliveredInputCost(double usualInputCost, double inputPrice, double nearbyTransportPerUnit)
        {
            if (usualInputCost <= 0) return 0;
            if (!(inputPrice > 0)) return usualInputCost;
            return usualInputCost * (1 + Math.Max(0, nearbyTransportPerUnit) / inputPrice);
        }
    }

    public struct Placement
    {
        public int Company, Site;
        public double Margin;
    }

    public static class SiteMatching
    {
        // Greedy matching: repeatedly take the company and site with the highest positive
        // margin, then remove both. A site therefore ends up with whichever seeking type
        // earns most there, and each company with its best site still free. Companies
        // with no positive margin anywhere are left out.
        public static List<Placement> Assign(double[,] margins, int maxPlacements = int.MaxValue)
        {
            int companies = margins.GetLength(0), sites = margins.GetLength(1);
            var placed = new List<Placement>();
            var companyTaken = new bool[companies];
            var siteTaken = new bool[sites];
            while (placed.Count < maxPlacements)
            {
                int bestC = -1, bestS = -1;
                double best = 0;
                for (int c = 0; c < companies; c++)
                {
                    if (companyTaken[c]) continue;
                    for (int s = 0; s < sites; s++)
                    {
                        if (siteTaken[s]) continue;
                        double m = margins[c, s];
                        if (m > best && !double.IsNaN(m)) { best = m; bestC = c; bestS = s; }
                    }
                }
                if (bestC < 0) break;
                companyTaken[bestC] = true; siteTaken[bestS] = true;
                placed.Add(new Placement { Company = bestC, Site = bestS, Margin = best });
            }
            return placed;
        }

        // The highest rent at which some seeking company would take a proposed premise:
        // its gross there, less what it could earn at its best other site. Null when no
        // company would take it at any positive rent.
        public static double? FillPrice(IEnumerable<(double grossAtProposal, double bestOtherMargin)> companies)
        {
            double? best = null;
            foreach (var (gross, other) in companies)
            {
                double bid = gross - Math.Max(0, other);
                if (bid > 0 && (best == null || bid > best)) best = bid;
            }
            return best;
        }
    }
}
