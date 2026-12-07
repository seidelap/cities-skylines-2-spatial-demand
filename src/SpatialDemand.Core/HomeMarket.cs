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
        // What getting to work from the home it has costs it in a day, as money.
        public double CurrentCommute;
        // The average happiness of its members now, 0 to 100, where it is known.
        public double? Happiness;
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

    // A home a household could bid for though none is free there: one like the homes
    // on a full street, at the rent and bills such a home has now.
    public sealed class HomeTarget
    {
        public double Rent, Bills;
    }

    // The city's residents on average: how happy they are, and what their homes are
    // worth to them (the home score plus wellbeing from what the cost leaves). It
    // stands for how happy a household is with a home worth that much, so that the
    // happiness of a household with no home yet can be told for any home.
    public struct ResidentAnchor
    {
        public double Happiness, Worth;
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
        // A household that would stay where it is has to gain this much, in points of
        // the home score, before it bids for another home. The game has no such
        // reluctance: it moves a household to any better-scoring home it finds. Two
        // points of wellbeing is a figure of the mod's own.
        public double StayBonus = 20;
        // Leaving the city is always open to a household. The world outside is taken
        // to offer this happiness: the level at which the game's own demand for homes
        // counts the city as neither drawing people in nor putting them off. No
        // household bids a rent at which it would be less happy in that home than
        // outside; one that has a home here would put up with a little less first,
        // by its reluctance to move. (The game itself only has a household leave when
        // it is unhappy, near 30.)
        public double OutsideHappiness = 45;
        // Where the game's wellbeing curve is flat, or held at its limit, more spare
        // money still counts a little, in points of wellbeing for each unit a person has
        // to spare a day: of two homes otherwise equal the cheaper is always the better.
        // The mod sets it to the small amount job choice uses; none unless set.
        public double TieBreak;

        // What a household has left a day for each of its members once the home (rent
        // and bills) and getting to work (as money) are paid for.
        public double Spare(HomeSeeker seeker, double cost, double commute = 0) =>
            Math.Max(0, seeker.Income - Math.Max(0, cost) - Math.Max(0, commute)) / Math.Max(1, seeker.Size);

        // The game's wellbeing for what a home's cost and the commute from it leave each
        // person, as the game holds it; none either way for a household with no income,
        // as in the game.
        public double Consumption(HomeSeeker seeker, double cost, double commute = 0)
        {
            if (!(seeker.Income > 0)) return 0;
            double spare = Spare(seeker, cost, commute);
            return Math.Min(Most, Math.Max(Least, Wellbeing(spare))) + TieBreak * spare;
        }

        // What a home is worth to a household: one figure for choosing a home and for
        // pricing one, so the two always agree.
        public double Total(HomeSeeker seeker, double score, double cost, double commute = 0) => score + Weight * Consumption(seeker, cost, commute);

        // The happiness below which a household would rather be outside the city. The
        // stay bonus is in points of the home score; ten of those are a point of
        // wellbeing and two of those a point of happiness.
        public double LeaveHappiness(HomeSeeker seeker) =>
            OutsideHappiness - (double.IsNegativeInfinity(seeker.CurrentScore) ? 0 : StayBonus / (2 * Weight));

        // What a home has to be worth to a household, score and wellbeing together,
        // for it to be as happy there as it would be outside the city. Happiness is
        // half health and half wellbeing, so a home worth 2 x Weight points more
        // makes a household one point happier. A household with a home is as happy as
        // it is now with what that home is worth to it; one with no home yet is taken
        // to be as happy as the average resident is with a home worth what theirs is.
        // Null where its happiness, or the residents', is not known.
        public double? LeaveWorth(HomeSeeker seeker, ResidentAnchor? residents)
        {
            double perPoint = 2 * Weight;
            if (!double.IsNegativeInfinity(seeker.CurrentScore))
                return seeker.Happiness.HasValue
                    ? Total(seeker, seeker.CurrentScore, seeker.CurrentCost, seeker.CurrentCommute) + perPoint * (LeaveHappiness(seeker) - seeker.Happiness.Value)
                    : (double?)null;
            return residents.HasValue ? residents.Value.Worth + perPoint * (OutsideHappiness - residents.Value.Happiness) : (double?)null;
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
        // knownBelow is a rent already known to leave the home better: the search starts there.
        public double? Bid(HomeSeeker seeker, double score, double bills, double? reference, double maxRent, double knownBelow = 0)
        {
            if (seeker.NeedsSupport) return null;
            double cap = Math.Min(maxRent, Ceiling(seeker, bills));
            if (!(cap > 0)) return null;
            if (!reference.HasValue) return cap;
            double target = reference.Value;
            if (!(Total(seeker, score, bills) > target)) return null;
            if (Total(seeker, score, bills + cap) >= target) return cap;
            double lo = Math.Max(0, Math.Min(knownBelow, cap)), hi = cap;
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

        // What a home has to be worth to a household before it bids for it: more than
        // what it ends up with anyway (a household that would stay where it is counts
        // staying for a little more), and at least what makes it as happy as it would
        // be outside the city. A household that ends up with no home has only the
        // second; with that not known either it has nothing to compare against.
        public static double?[] References(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOutcome> outcomes,
            HomeValuation valuation, ResidentAnchor? residents)
        {
            var result = new double?[seekers.Count];
            for (int h = 0; h < seekers.Count; h++)
            {
                double? otherwise = outcomes[h].Housed
                    ? valuation.Total(seekers[h], outcomes[h].Score, outcomes[h].Cost) + (outcomes[h].Option < 0 ? valuation.StayBonus : 0)
                    : (double?)null;
                double? outside = valuation.LeaveWorth(seekers[h], residents);
                result[h] = otherwise.HasValue && outside.HasValue ? Math.Max(otherwise.Value, outside.Value) : otherwise ?? outside;
            }
            return result;
        }

        // Bids for homes on full streets. Each household bids for every one it would
        // rather have, at the rent and bills such a home has now, than what it ends up
        // with anyway (staying counts for a little more): the game's score must rank it
        // higher, as the game moves a household only for a better-scoring home, and it
        // must be worth more to the household at that rent. Its bid there is the rent
        // at which that home would stop being worth more: the most it would pay. So
        // every bid is above the rent now. Returns the bids on each target, highest first.
        public static List<double>[] Bids(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOutcome> outcomes,
            IReadOnlyList<double?> references, IReadOnlyList<HomeTarget> targets, Func<int, int, double> score,
            HomeValuation valuation, double maxRent)
        {
            var bids = new List<double>[targets.Count];
            for (int t = 0; t < bids.Length; t++) bids[t] = new List<double>();
            for (int h = 0; h < seekers.Count; h++)
            {
                var seeker = seekers[h];
                if (seeker.NeedsSupport) continue;
                var reference = references[h];
                for (int t = 0; t < targets.Count; t++)
                {
                    var target = targets[t];
                    if (!(target.Rent < valuation.Ceiling(seeker, target.Bills))) continue;
                    double s = score(h, t);
                    if (!(s > outcomes[h].Score)) continue;
                    if (reference.HasValue && !(valuation.Total(seeker, s, target.Rent + target.Bills) > reference.Value)) continue;
                    var bid = valuation.Bid(seeker, s, target.Bills, reference, maxRent, target.Rent);
                    if (bid.HasValue && bid.Value > target.Rent) bids[t].Add(bid.Value);
                }
            }
            foreach (var list in bids) list.Sort((a, b) => b.CompareTo(a));
            return bids;
        }

        // The highest rent per home at which every home in the proposal would be taken
        // if it and everything under construction were finished now: households choose
        // by the game's score, and take the proposal only at a rent within what they
        // would offer for it. Null if too few would offer anything.
        public static double? FillPrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            int proposal, Func<int, int, double> score, HomeValuation valuation, ResidentAnchor? residents, double maxRent)
        {
            var proposed = options[proposal];
            if (proposed.Units <= 0) return null;
            var references = References(seekers, Settle(seekers, options, score, proposal), valuation, residents);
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
