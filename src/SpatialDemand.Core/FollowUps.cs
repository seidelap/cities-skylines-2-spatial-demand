using System;
using System.Collections.Generic;

namespace SpatialDemand.Core
{
    // Site-led company entry: which business type a vacant site calls for.
    public static class CompanyEntry
    {
        // The candidate with the highest positive advantage, or -1. Only candidates the
        // city already has somewhere count, so there is evidence for their figures.
        public static int Best(IReadOnlyList<(double advantage, bool evidenced)> candidates)
        {
            int best = -1;
            double top = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                var (advantage, evidenced) = candidates[i];
                if (!evidenced || double.IsNaN(advantage) || advantage <= top) continue;
                top = advantage; best = i;
            }
            return best;
        }

        // A site must sit empty for a while first, so the game's own entry and business
        // placement get the first chance to fill it.
        public static bool VacantLongEnough(uint now, uint vacantSince, uint minimumFrames) =>
            unchecked(now - vacantSince) >= minimumFrames;
    }

    // Outside trade with depth: the outside price of a product moves with how much the
    // city trades of it. Exports push the price the city receives down; imports push the
    // price it pays up. Expressed as a surcharge per unit on top of the game's own
    // transport cost, as a share of the product's price that saturates.
    public sealed class TradeDepthRules
    {
        public double Depth = 0.3;          // the largest share of the price the surcharge can reach
        public double HalfVolume = 20000;   // net trade at which half of that is reached
    }

    public static class TradeDepth
    {
        // The price multiplier the city's trade position calls for: above one for a net
        // importer, below one for a net exporter.
        public static double Target(double netTrade, TradeDepthRules rules)
        {
            var (imp, exp) = Surcharges(netTrade, 1, rules);
            return 1 + imp - exp;
        }

        // Moves a multiplier toward its target by at most maxStep, so prices drift.
        public static double Approach(double current, double target, double maxStep)
        {
            double d = target - current;
            if (Math.Abs(d) <= maxStep) return target;
            return current + Math.Sign(d) * maxStep;
        }

        // netTrade: positive for net exports, negative for net imports, in units.
        public static (double importSurcharge, double exportSurcharge) Surcharges(double netTrade, double price, TradeDepthRules rules)
        {
            if (!(price > 0) || !(rules.Depth > 0) || !(rules.HalfVolume > 0)) return (0, 0);
            double volume = Math.Abs(netTrade);
            double share = rules.Depth * volume / (volume + rules.HalfVolume);
            double surcharge = share * price;
            return netTrade < 0 ? (surcharge, 0) : (0, surcharge);
        }
    }

    // Local wages: a premium on the citywide wage for one workplace, stepped by how
    // hard its jobs are to fill from the people living near it.
    public sealed class WageRules
    {
        public double Step = 0.02;
        public double Min = -0.2;
        public double Max = 0.5;
        // Nearby unemployed per open job above which pay drifts down.
        public double Slack = 3;
    }

    public enum WageStep { Hold, Up, Down }

    public static class LocalWage
    {
        public static (double premium, WageStep step) Step(double premium, int openJobs, double nearbyUnemployed, WageRules rules)
        {
            double p = Math.Min(rules.Max, Math.Max(rules.Min, premium));
            if (openJobs > 0 && nearbyUnemployed < openJobs)
            {
                double up = Math.Min(rules.Max, p + rules.Step);
                return (up, up > p ? WageStep.Up : WageStep.Hold);
            }
            if (nearbyUnemployed > rules.Slack * Math.Max(1, openJobs))
            {
                double down = Math.Max(rules.Min, p - rules.Step);
                return (down, down < p ? WageStep.Down : WageStep.Hold);
            }
            return (p, WageStep.Hold);
        }

        // The day's premium for one worker: citywide wage times the premium. Negative
        // means the worker receives less than the citywide wage.
        public static int DailyAmount(int citywideWage, double premium) =>
            (int)Math.Round(citywideWage * premium);
    }
}
