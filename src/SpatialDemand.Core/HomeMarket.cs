using System;
using System.Collections.Generic;
using System.Linq;

namespace SpatialDemand.Core
{
    // A household that looked for a home recently. CurrentScore is the game's score
    // of the home it has (negative infinity if none): it moves only for a better one.
    public sealed class HomeSeeker
    {
        public double Income;
        public int Size = 1;
        public bool NeedsSupport;
        public double CurrentScore = double.NegativeInfinity;
        // What the home it has costs it in a day: rent plus the home's own bills.
        public double CurrentCost;
    }

    // Free homes in one building or proposal, at one rent per home. Bills are what a
    // household there pays for the home itself each day besides rent: its share of
    // the building's upkeep and of the city's fees.
    public sealed class HomeOption
    {
        public int Units;
        public double Rent;
        public double Bills;
    }

    // A home and what it costs: the game's score of it, and rent plus bills.
    public struct HomeDeal
    {
        public double Score, Cost;
    }

    // What a household ends up with when everyone has chosen by the game's rule.
    public struct HomeOutcome
    {
        public double Score, Cost;
        // The option it took, or -1 if it stays where it is or has no home.
        public int Option;
        public bool Housed => !double.IsNegativeInfinity(Score);
    }

    // What a home is worth to a household: the game's home score plus the wellbeing
    // the game gives it for what its income leaves after the home is paid for. The
    // game's home score has no rent in it; its happiness has this term, weighted like
    // the other parts of a home's quality. Put together, a dearer home is worth less,
    // and by more to a household with less to spare.
    public sealed class HomeValuation
    {
        // The game's wellbeing for a spare income per person per day.
        public Func<double, double> Wellbeing = spare => 0;
        // The game counts a home's quality ten times in its score.
        public double Weight = 10;
        // The game holds this wellbeing between these.
        public double Least = -40, Most = 40;

        public double Total(HomeSeeker seeker, double score, double cost)
        {
            if (!(seeker.Income > 0)) return score;
            double spare = Math.Max(0, seeker.Income - Math.Max(0, cost)) / Math.Max(1, seeker.Size);
            return score + Weight * Math.Min(Most, Math.Max(Least, Wellbeing(spare)));
        }

        // The most rent a household can pay for a home with these bills: the game lets
        // it rent anything below its income; here the home's bills come out of that too.
        public double Ceiling(HomeSeeker seeker, double bills) =>
            Math.Min(seeker.Income - 0.01, seeker.Income - Math.Max(0, bills));

        // The most rent a household would offer for a home: the rent at which the home
        // stops being better than what it gets otherwise (reference, a total as above).
        // Null if it would not offer anything: it is supported and pays with money it
        // does not have, it cannot afford the home, or the home is no better for it
        // even free. With nothing to compare against it offers all it can pay.
        public double? Bid(HomeSeeker seeker, double score, double bills, double? reference, double maxRent)
        {
            if (seeker.NeedsSupport) return null;
            double cap = Math.Min(maxRent, Ceiling(seeker, bills));
            if (!(cap > 0)) return null;
            if (!reference.HasValue) return cap;
            double target = reference.Value;
            if (!(Total(seeker, score, bills) > target)) return null;
            if (Total(seeker, score, bills + cap) >= target) return cap;
            double lo = 0, hi = cap;
            for (int i = 0; i < 40; i++)
            {
                double mid = 0.5 * (lo + hi);
                if (Total(seeker, score, bills + mid) >= target) lo = mid; else hi = mid;
            }
            return lo > 0 ? lo : (double?)null;
        }
    }

    public static class HomeMarket
    {
        // The game's rule: rent below income, unless the household is supported.
        public static bool Affordable(HomeSeeker seeker, double rent) => seeker.NeedsSupport || rent < seeker.Income;

        // Households take, in turn, the best-scoring home they can afford among those
        // still free, if it beats the home they have. This is how the game chooses:
        // by its home score alone. Returns homes taken per option.
        public static int[] Project(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            Func<int, int, double> score) => Take(seekers, options, score, -1, null, null);

        // The same, with one option being priced: a household takes that one only at a
        // rent within what it would offer for it. skip leaves an option out.
        private static int[] Take(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            Func<int, int, double> score, int priced, double?[]? bids, HomeOutcome[]? outcomes, int skip = -1)
        {
            var taken = new int[options.Count];
            for (int h = 0; h < seekers.Count; h++)
            {
                var seeker = seekers[h];
                int best = -1;
                double bestScore = seeker.CurrentScore;
                for (int o = 0; o < options.Count; o++)
                {
                    if (o == skip || taken[o] >= options[o].Units) continue;
                    bool within = o == priced ? bids![h].HasValue && options[o].Rent <= bids[h]!.Value : Affordable(seeker, options[o].Rent);
                    if (!within) continue;
                    double s = score(h, o);
                    if (s > bestScore) { bestScore = s; best = o; }
                }
                if (best >= 0) taken[best]++;
                if (outcomes != null)
                    outcomes[h] = new HomeOutcome
                    {
                        Score = bestScore, Option = best,
                        Cost = best >= 0 ? options[best].Rent + options[best].Bills : seeker.CurrentCost,
                    };
            }
            return taken;
        }

        // What each household ends up with by the game's rule: the home it takes, or
        // the one it already had. skip leaves an option out, such as a proposal.
        public static HomeOutcome[] Settle(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            Func<int, int, double> score, int skip = -1)
        {
            var outcomes = new HomeOutcome[seekers.Count];
            Take(seekers, options, score, -1, null, outcomes, skip);
            return outcomes;
        }

        // What each household compares a home against: what it ends up with anyway. A
        // household that ends up with no home compares against the typical resident's
        // home at the typical cost, as it would be for this household; with no typical
        // home known it has nothing to compare against.
        public static double?[] References(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOutcome> outcomes,
            HomeValuation valuation, HomeDeal? typical)
        {
            var result = new double?[seekers.Count];
            for (int h = 0; h < seekers.Count; h++)
                result[h] = outcomes[h].Housed ? valuation.Total(seekers[h], outcomes[h].Score, outcomes[h].Cost)
                    : typical.HasValue ? valuation.Total(seekers[h], typical.Value.Score, typical.Value.Cost) : (double?)null;
            return result;
        }

        // What each household would offer for one more home, highest first, among those
        // the game's score would send there. Knock-on moves are ignored, which is fair
        // for a single home.
        public static List<double> Offers(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOutcome> outcomes,
            IReadOnlyList<double?> references, Func<int, double> scoreOfUnit, double unitBills, HomeValuation valuation, double maxRent)
        {
            var offers = new List<double>();
            for (int h = 0; h < seekers.Count; h++)
            {
                double s = scoreOfUnit(h);
                if (!(s > outcomes[h].Score)) continue;
                var bid = valuation.Bid(seekers[h], s, unitBills, references[h], maxRent);
                if (bid.HasValue) offers.Add(bid.Value);
            }
            offers.Sort((a, b) => b.CompareTo(a));
            return offers;
        }

        // The rent one more home would fetch: the most any household would offer for it.
        public static double? OneMorePrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOutcome> outcomes,
            IReadOnlyList<double?> references, Func<int, double> scoreOfUnit, double unitBills, HomeValuation valuation, double maxRent)
        {
            var offers = Offers(seekers, outcomes, references, scoreOfUnit, unitBills, valuation, maxRent);
            return offers.Count > 0 ? offers[0] : (double?)null;
        }

        // The highest rent per home at which every home in the proposal would be taken
        // if it and everything under construction were finished now: households choose
        // by the game's score, and take the proposal only at a rent within what they
        // would offer for it. Null if too few would offer anything.
        public static double? FillPrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            int proposal, Func<int, int, double> score, HomeValuation valuation, HomeDeal? typical, double maxRent)
        {
            var proposed = options[proposal];
            if (proposed.Units <= 0) return null;
            var references = References(seekers, Settle(seekers, options, score, proposal), valuation, typical);
            var bids = new double?[seekers.Count];
            for (int h = 0; h < seekers.Count; h++)
                bids[h] = valuation.Bid(seekers[h], score(h, proposal), proposed.Bills, references[h], maxRent);
            var candidates = bids.Where(b => b.HasValue).Select(b => b!.Value).Distinct().OrderBy(r => r).ToList();
            if (candidates.Count == 0) return null;
            double original = proposed.Rent;
            try
            {
                bool Fills(double rent)
                {
                    proposed.Rent = rent;
                    return Take(seekers, options, score, proposal, bids, null)[proposal] >= proposed.Units;
                }
                if (!Fills(candidates[0])) return null;
                int lo = 0, hi = candidates.Count - 1;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (Fills(candidates[mid])) lo = mid; else hi = mid - 1;
                }
                return candidates[lo];
            }
            finally { proposed.Rent = original; }
        }
    }
}
