using System;
using System.Collections.Generic;

namespace SpatialDemand.Core
{
    // Getting to work, as money a day: each worker's trip one way, in the game's commute
    // units, valued as job choice values it (time at a share of the worker's hourly pay,
    // growing with the square of the time beyond an hour).
    public static class HomeCommute
    {
        public static double Trip(double units, double hourlyPay, double valueShare) =>
            JobChoice.CommuteCost(new JobOption { CommuteHours = JobChoice.CommuteHours(units), HourlyPay = hourlyPay }, valueShare);
    }

    // A household choosing among homes: for each place it could live, what that place is
    // worth to it apart from the rent there (the game's home score, the home's bills, and
    // its commute from there as money), which of them it lives in now, and what leaving
    // the city would be worth to it, as a total like any home's.
    public sealed class HomeChooser
    {
        public HomeSeeker Seeker = new HomeSeeker();
        // How many households it stands for.
        public double Weight = 1;
        // The places it considers, as indexes into the caller's list, with each one's
        // score, bills and commute.
        public int[] Places = Array.Empty<int>();
        public double[] Scores = Array.Empty<double>(), Bills = Array.Empty<double>(), Commutes = Array.Empty<double>();
        // The entry in Places it lives in now, or -1.
        public int Current = -1;
        public double? Outside;
    }

    // One rule for choosing a home and for pricing homes. A household takes the place
    // worth most to it at the rent there now, counting its reluctance to move for the
    // place it has, and leaves the city if leaving is worth more than every place it
    // can afford. Rents are the prices at which no place is wanted by more households
    // than it has homes: the same households, choosing by the same rule.
    public static class HomeAuction
    {
        // What one of its places is worth to a household at this rent; NaN where it
        // cannot pay that rent (the game lets a household rent below its income, and here
        // the home's bills come out of that too).
        public static double Value(HomeValuation valuation, HomeChooser c, int k, double rent)
        {
            if (!(rent < valuation.Ceiling(c.Seeker, c.Bills[k]))) return double.NaN;
            return valuation.Total(c.Seeker, c.Scores[k], rent + c.Bills[k], c.Commutes[k]) + (k == c.Current ? valuation.StayBonus : 0);
        }

        // The entry in c.Places a household takes at these rents (by place index), or -1
        // to leave the city. value is what the choice is worth to it; second what the
        // best other choice is worth (leaving counts as a choice). skip leaves an entry out.
        public static int Choose(HomeValuation valuation, HomeChooser c, IReadOnlyList<double> rents, out double value, out double second, int skip = -1)
        {
            int best = -1;
            value = c.Outside ?? double.NegativeInfinity;
            second = double.NegativeInfinity;
            for (int k = 0; k < c.Places.Length; k++)
            {
                if (k == skip) continue;
                double v = Value(valuation, c, k, rents[c.Places[k]]);
                if (double.IsNaN(v)) continue;
                if (v > value) { second = value; value = v; best = k; }
                else if (v > second) second = v;
            }
            return best;
        }

        // Keeps only the places worth most to a household at these rents, and the one it
        // lives in: rents only go up in an auction, so a place far down its list at the
        // start is not one it ends up choosing. Places it cannot pay for go too. A new
        // chooser; the one given is left as it was, to be filled again for the next.
        public static HomeChooser Kept(HomeValuation valuation, HomeChooser c, IReadOnlyList<double> rents, int most)
        {
            var ranked = new List<(double value, int k)>(c.Places.Length);
            for (int k = 0; k < c.Places.Length; k++)
            {
                double v = Value(valuation, c, k, rents[c.Places[k]]);
                if (k == c.Current || !double.IsNaN(v)) ranked.Add((k == c.Current ? double.PositiveInfinity : v, k));
            }
            ranked.Sort((a, b) => b.value.CompareTo(a.value));
            int n = Math.Min(ranked.Count, Math.Max(1, most) + (c.Current >= 0 ? 1 : 0));
            var places = new int[n];
            var scores = new double[n]; var bills = new double[n]; var commutes = new double[n];
            int current = -1;
            for (int i = 0; i < n; i++)
            {
                int k = ranked[i].k;
                places[i] = c.Places[k]; scores[i] = c.Scores[k]; bills[i] = c.Bills[k]; commutes[i] = c.Commutes[k];
                if (k == c.Current) current = i;
            }
            return new HomeChooser
            {
                Seeker = c.Seeker, Weight = c.Weight, Outside = c.Outside,
                Places = places, Scores = scores, Bills = bills, Commutes = commutes, Current = current,
            };
        }

        // The highest rent at which a household would still take this entry over the
        // best of everything else (worth `otherwise`), searched between the rent now and
        // what it can pay.
        public static double Highest(HomeValuation valuation, HomeChooser c, int k, double from, double otherwise)
        {
            double cap = valuation.Ceiling(c.Seeker, c.Bills[k]);
            double lo = from, hi = cap;
            if (!(hi > lo)) return lo;
            if (Value(valuation, c, k, hi - 1e-6) >= otherwise) return hi;
            for (int i = 0; i < 40 && hi - lo > Math.Max(1e-4, lo * 1e-6); i++)
            {
                double mid = 0.5 * (lo + hi);
                double v = Value(valuation, c, k, mid);
                if (!double.IsNaN(v) && v >= otherwise) lo = mid; else hi = mid;
            }
            return lo;
        }

        public sealed class Result
        {
            public double[] Rents = Array.Empty<double>();
            // Households wanting each place at the final rents.
            public double[] Demand = Array.Empty<double>();
            // Each household's choice, as an entry in its Places, or -1 for leaving.
            public int[] Choices = Array.Empty<int>();
            public int Rounds;
            // False if it stopped at the most rounds with some place still wanted by more
            // households than it has homes.
            public bool Settled;
            // Places wanted by more than they have homes at the rents it started from.
            public int OverAtStart;
        }

        // An ascending auction: every household takes the place worth most to it; where
        // a place is wanted by more households than it has homes, its rent goes up to the
        // highest rent the marginal household would pay for it rather than its next best
        // choice, so that the households who want it least drop out. Repeated until no
        // place is wanted by more than it has, or for at most maxRounds. Rents never fall
        // here. capacity is homes per place, in households.
        public static Result Run(HomeValuation valuation, IReadOnlyList<HomeChooser> choosers, IReadOnlyList<double> startRents, IReadOnlyList<double> capacity, int maxRounds = 40)
        {
            var market = new Market(valuation, choosers, startRents, capacity, maxRounds);
            while (!market.Done) market.Round();
            return market.Result;
        }

        // The same auction a round at a time, so that a caller can spread the rounds
        // over several updates.
        public sealed class Market
        {
            private readonly HomeValuation valuation;
            private readonly IReadOnlyList<HomeChooser> choosers;
            private readonly IReadOnlyList<double> capacity;
            private readonly int maxRounds;
            private readonly double[] seconds;
            private int round;
            public readonly Result Result;
            public bool Done { get; private set; }

            public Market(HomeValuation valuation, IReadOnlyList<HomeChooser> choosers, IReadOnlyList<double> startRents, IReadOnlyList<double> capacity, int maxRounds = 40)
            {
                this.valuation = valuation; this.choosers = choosers; this.capacity = capacity; this.maxRounds = maxRounds;
                int places = startRents.Count;
                var rents = new double[places];
                for (int t = 0; t < places; t++) rents[t] = Math.Max(0, startRents[t]);
                Result = new Result { Rents = rents, Choices = new int[choosers.Count], Demand = new double[places] };
                seconds = new double[choosers.Count];
            }

            private bool Over(int t) => Result.Demand[t] > capacity[t] * (1 + 1e-9) + 1e-9;

            // Every household chooses at the rents now; places wanted by more than they
            // have go up. Done once none is, or after the most rounds.
            public void Round()
            {
                if (Done) return;
                var rents = Result.Rents;
                var demand = Result.Demand;
                Array.Clear(demand, 0, demand.Length);
                for (int h = 0; h < choosers.Count; h++)
                {
                    var c = choosers[h];
                    int k = Choose(valuation, c, rents, out _, out seconds[h]);
                    Result.Choices[h] = k;
                    if (k >= 0) demand[c.Places[k]] += c.Weight;
                }
                var over = new List<int>();
                for (int t = 0; t < demand.Length; t++)
                    if (Over(t)) over.Add(t);
                if (round == 0) Result.OverAtStart = over.Count;
                Result.Rounds = round;
                if (over.Count == 0) { Result.Settled = true; Done = true; return; }
                if (round >= maxRounds) { Done = true; return; }
                round++;
                // Who wants each place that is over, and the most each would pay for it.
                var wanting = new Dictionary<int, List<(double highest, double weight)>>();
                foreach (int t in over) wanting[t] = new List<(double, double)>();
                for (int h = 0; h < choosers.Count; h++)
                {
                    int k = Result.Choices[h];
                    if (k < 0) continue;
                    var c = choosers[h];
                    int t = c.Places[k];
                    if (!wanting.TryGetValue(t, out var list)) continue;
                    list.Add((Highest(valuation, c, k, rents[t], seconds[h]), c.Weight));
                }
                var next = new Dictionary<int, double>();
                foreach (var kv in wanting)
                {
                    int t = kv.Key;
                    var list = kv.Value;
                    list.Sort((a, b) => b.highest.CompareTo(a.highest));
                    double kept = 0, rent = rents[t];
                    foreach (var (highest, weight) in list)
                    {
                        kept += weight;
                        // The first household that does not fit sets the rent: just above
                        // the most it would pay, so that it and everyone below it prefer
                        // their next choice.
                        if (kept > capacity[t] * (1 + 1e-9) + 1e-9) { rent = highest; break; }
                    }
                    next[t] = Math.Max(rent * (1 + 1e-6) + 1e-6, rents[t] * (1 + 1e-6) + 1e-6);
                }
                foreach (var kv in next) rents[kv.Key] = kv.Value;
            }
        }
    }
}
