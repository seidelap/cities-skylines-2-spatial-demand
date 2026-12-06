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

    // One use on a street at its check: homes, shops, industry or offices.
    public struct UseOnStreet
    {
        public int Units, Occupied;
        public double RentPerUnit;
        public double? FillPriceForOneMore;
        public bool Full => Units > 0 && Occupied >= Units;
    }

    public sealed class LandValueRules
    {
        // A street whose units pull less than this either way, on balance, holds.
        public double Balance = 0.02;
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

        // How one unit pulls on its street's land value, between -1 and 1.
        //   - An empty unit pulls down in full: nobody took it at this rent.
        //   - An occupied unit pulls up when someone outside would pay more for a unit
        //     like it, by how much more, as a share of the rent. That only counts where
        //     its use fills the street: nobody needs one more unit beside an empty one.
        //   - An occupied unit pulls down when its own occupant cannot cover the rent,
        //     by the shortfall as a share of the rent.
        public static double UnitPull(bool occupied, double rent, bool useFillsStreet, double? outsideBid, double? occupantCanPay)
        {
            if (!occupied) return -1;
            double scale = rent > 0 ? rent : 1;
            if (useFillsStreet && outsideBid.HasValue && outsideBid.Value > rent)
                return Math.Min(1, (outsideBid.Value - rent) / scale);
            if (occupantCanPay.HasValue && occupantCanPay.Value < rent)
                return Math.Max(-1, (occupantCanPay.Value - rent) / scale);
            return 0;
        }

        // A street's land value moves by the average pull of the units on it, each
        // weighted by the rent it stands for. One building can neither hold a street up
        // nor drag it down, over- and under-priced units balance out, and empty units
        // pull the value down in proportion to their share of the street.
        public static (double value, LandValueStep step, string reason) StepByPull(double current, double weightedPull, double weight,
            int underConstruction, LandValueRules rules)
        {
            double clamped = Math.Min(rules.Max, Math.Max(rules.Min, current));
            if (!(weight > 0)) return (clamped, LandValueStep.Hold, underConstruction > 0 ? "units-under-construction" : "no-units");
            double pull = Math.Max(-1, Math.Min(1, weightedPull / weight));
            // More units are on their way: wait for them before raising the street.
            if (underConstruction > 0 && pull > 0) return (clamped, LandValueStep.Hold, "units-under-construction");
            if (Math.Abs(pull) < rules.Balance) return (clamped, LandValueStep.Hold, "balanced");
            double size = Math.Max(rules.MinimumStep, Math.Abs(clamped) * rules.StepFraction) * pull;
            double next = Math.Min(rules.Max, Math.Max(rules.Min, clamped + size));
            if (next > clamped) return (next, LandValueStep.Up, "pulled-up");
            if (next < clamped) return (next, LandValueStep.Down, "pulled-down");
            return (clamped, LandValueStep.Hold, pull > 0 ? "at-the-highest" : "at-the-lowest");
        }

        // The rent at which a full street's homes would go to as many bidders as it has
        // homes: the Nth highest bid, N the number of homes. Null where fewer bid than
        // there are homes; the street then moves by the pull of its units alone.
        public static double? ClearingBid(IReadOnlyList<double> bidsHighestFirst, int homes) =>
            homes > 0 && bidsHighestFirst.Count >= homes ? bidsHighestFirst[homes - 1] : (double?)null;

        // The bids for one street's homes, each counting for as many households as the
        // household looked at stands for. Bids come in over several updates; only the
        // highest are kept, as many as can matter.
        public sealed class WeightedBids
        {
            private readonly List<(double bid, double weight)> list = new List<(double, double)>();
            private bool sorted = true;
            // Every household that bid, counted by weight, including bids no longer kept.
            public double Households { get; private set; }

            public int Kept => list.Count;
            public double Highest { get { Sort(); return list.Count > 0 ? list[0].bid : double.NaN; } }

            public void Add(double bid, double weight)
            {
                if (!(weight > 0) || double.IsNaN(bid)) return;
                list.Add((bid, weight));
                Households += weight;
                sorted = false;
            }

            private void Sort()
            {
                if (sorted) return;
                list.Sort((a, b) => b.bid.CompareTo(a.bid));
                sorted = true;
            }

            // Drops the lower bids beyond the highest that together count for this many households.
            public void Trim(double households)
            {
                Sort();
                double sum = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    sum += list[i].weight;
                    if (sum >= households) { list.RemoveRange(i + 1, list.Count - i - 1); return; }
                }
            }

            // Every weight times this, as when the bids were gathered over several looks.
            public void Scale(double factor)
            {
                for (int i = 0; i < list.Count; i++) list[i] = (list[i].bid, list[i].weight * factor);
                Households *= factor;
            }

            // The bid of the household k from the top, k counted from 0. Null if fewer bid.
            public double? At(int k)
            {
                Sort();
                double sum = 0;
                foreach (var (bid, weight) in list)
                {
                    sum += weight;
                    if (sum >= k + 1 - 1e-9) return bid;
                }
                return null;
            }

            // The Nth highest bid, N the number of homes; null where fewer bid than that.
            public double? Clearing(int homes) => homes > 0 ? At(homes - 1) : (double?)null;
        }

        // The land value one check takes a street to, toward the rent of its clearing bid:
        // half the way there, as a ratio of rents, so that it closes in on that rent without
        // passing it, however far above the rent the bids are. The game's rent is
        // rentAtZero + rentPerValue x land value. Never lower than the value now.
        public static double TowardClearing(double value, double rentNow, double clearingRent, double rentAtZero, double rentPerValue, double max)
        {
            if (!(rentNow > 0) || !(clearingRent > rentNow) || !(rentPerValue > 0)) return value;
            double rent = rentNow * Math.Sqrt(clearingRent / rentNow);
            return Math.Min(max, Math.Max(value, (rent - rentAtZero) / rentPerValue));
        }

        // A street has one land value and every rent on it follows, so where several
        // uses share a street the strongest sets it. The street rises while any use
        // that fills it would pay more, and it falls only when no use fills it. A use
        // that cannot pay what another does stands empty there: the street has become
        // unsuitable for it, and its empty units do not pull the value down.
        public static StreetState Strongest(IReadOnlyList<UseOnStreet> uses, int underConstruction, int emptyDays)
        {
            int units = 0, occupied = 0, best = -1;
            double room = double.NegativeInfinity;
            for (int i = 0; i < uses.Count; i++)
            {
                var u = uses[i];
                units += u.Units; occupied += Math.Min(u.Units, u.Occupied);
                if (!u.Full) continue;
                double left = u.FillPriceForOneMore.HasValue ? u.FillPriceForOneMore.Value - u.RentPerUnit : double.NegativeInfinity;
                if (best < 0 || left > room) { best = i; room = left; }
            }
            if (best < 0)
                return new StreetState { Units = units, Occupied = occupied, UnderConstruction = underConstruction, EmptyDays = emptyDays };
            var holder = uses[best];
            return new StreetState
            {
                Units = holder.Units, Occupied = holder.Units, UnderConstruction = underConstruction, EmptyDays = 0,
                RentPerUnit = holder.RentPerUnit, FillPriceForOneMore = holder.FillPriceForOneMore,
            };
        }

        // Whether some use fills the street, which holds its value where it is.
        public static bool Held(IReadOnlyList<UseOnStreet> uses)
        {
            for (int i = 0; i < uses.Count; i++) if (uses[i].Full) return true;
            return false;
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
        // The rent a proposed building has to fill at. A street's land value falls to
        // meet a building that stands empty, so the test is the rent on floor-value
        // land; but not where another use fills the street and holds its value, since
        // there the building would be charged the street's rent as it is.
        public static double RentToCover(double floorRent, double rentOnTheStreetNow, bool heldByAnotherUse) =>
            heldByAnotherUse ? Math.Max(floorRent, rentOnTheStreetNow) : floorRent;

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
