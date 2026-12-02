using System;
using System.Collections.Generic;

namespace SpatialDemand.Core
{
    // What a street segment looked like at its daily check.
    public struct StreetState
    {
        public int Units, Occupied, UnderConstruction;
        // Consecutive daily checks with at least one empty unit.
        public int EmptyDays;
        // Rent per unit now, and the highest rent at which one more unit like the
        // street's would fill (null if it would not fill at all).
        public double RentPerUnit;
        public double? FillPriceForOneMore;
    }

    public sealed class LandValueRules
    {
        public double StepFraction = 0.05;
        public double MinimumStep = 0.5;
        public double Min = 0;
        public double Max = 300;
        public int EmptyDaysBeforeStepDown = 1;
    }

    public enum LandValueStep { Hold, Down, Up }

    public static class MarketLandValue
    {
        public static (double value, LandValueStep step, string reason) Step(double current, StreetState s, LandValueRules rules)
        {
            double clamped = Math.Min(rules.Max, Math.Max(rules.Min, current));
            double size = Math.Max(rules.MinimumStep, Math.Abs(clamped) * rules.StepFraction);
            if (s.Units + s.UnderConstruction <= 0) return (clamped, LandValueStep.Hold, "no-units");
            if (s.Occupied < s.Units)
            {
                if (s.EmptyDays < rules.EmptyDaysBeforeStepDown) return (clamped, LandValueStep.Hold, "empty-recently");
                double down = Math.Max(rules.Min, clamped - size);
                return (down, down < clamped ? LandValueStep.Down : LandValueStep.Hold, "empty-units");
            }
            if (s.UnderConstruction > 0) return (clamped, LandValueStep.Hold, "units-under-construction");
            if (s.FillPriceForOneMore == null || !(s.FillPriceForOneMore > s.RentPerUnit))
                return (clamped, LandValueStep.Hold, "full-no-higher-bid");
            double up = Math.Min(rules.Max, clamped + size);
            return (up, up > clamped ? LandValueStep.Up : LandValueStep.Hold, "full-higher-bid");
        }

        // Where a segment's value starts. When a city is first seen, every street keeps
        // the value it has. Later, a piece of a street that was split or replaced keeps
        // that street's value, and any other new street starts at its neighbours' average.
        public static double StartFor(bool firstSight, double own, double? replaced, IEnumerable<double> neighbourValues)
        {
            if (firstSight) return own;
            if (replaced.HasValue && !double.IsNaN(replaced.Value)) return replaced.Value;
            return Start(neighbourValues, own);
        }

        // A new street starts at the average of its neighbours' values.
        public static double Start(IEnumerable<double> neighbourValues, double fallback)
        {
            double sum = 0; int n = 0;
            foreach (var v in neighbourValues) { if (double.IsNaN(v)) continue; sum += v; n++; }
            return n > 0 ? sum / n : fallback;
        }
    }

    public static class ConstructionGate
    {
        // Build if a fill price exists and covers the rent the building would charge on
        // floor-value land. The margin above that floor ranks proposals.
        public static (bool build, double margin, string reason) Decide(double? fillPrice, double floorRent)
        {
            if (fillPrice == null) return (false, double.NegativeInfinity, "would-not-fill");
            double margin = fillPrice.Value - floorRent;
            return margin >= 0 ? (true, margin, "fills-above-floor") : (false, margin, "fills-below-floor");
        }
    }

    // A rolling share of recent proposals, per kind, that had a profitable fill price.
    public sealed class DemandTally
    {
        private readonly int window;
        private readonly Dictionary<string, Queue<bool>> outcomes = new Dictionary<string, Queue<bool>>();
        public DemandTally(int window) { this.window = Math.Max(1, window); }

        public void Add(string kind, bool profitable)
        {
            if (!outcomes.TryGetValue(kind, out var q)) outcomes[kind] = q = new Queue<bool>();
            q.Enqueue(profitable);
            while (q.Count > window) q.Dequeue();
        }

        // Null when nothing of this kind has been judged yet.
        public double? Share(string kind)
        {
            if (!outcomes.TryGetValue(kind, out var q) || q.Count == 0) return null;
            int yes = 0;
            foreach (var b in q) if (b) yes++;
            return (double)yes / q.Count;
        }

        public int Count(string kind) => outcomes.TryGetValue(kind, out var q) ? q.Count : 0;

        // Forgets everything, for example when another city is loaded.
        public void Clear() => outcomes.Clear();
    }
}
