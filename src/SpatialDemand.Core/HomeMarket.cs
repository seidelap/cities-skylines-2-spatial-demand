using System;
using System.Collections.Generic;
using System.Linq;

namespace SpatialDemand.Core
{
    // A household that looked for a home recently. CurrentScore is the score of the
    // home it has (negative infinity if none): it moves only for a better one.
    public sealed class HomeSeeker
    {
        public double Income;
        public double CurrentScore = double.NegativeInfinity;
        public bool NeedsSupport;
        // Everything the household spends in a day apart from rent and its home's own
        // bills: shopping at the rate the game has it consume, other spending, school
        // fees, and what it sets aside to build a cushion.
        public double Spending;

        // The most rent the household would offer for a home, before that home's own
        // bills: what its income leaves after its other spending. The game lets it
        // rent anything below its whole income, but a rent set by that leaves nothing
        // to live on. A supported household can take a home at any rent and pays with
        // money it does not have, so it does not bid a rent up.
        public double Bid => NeedsSupport ? 0 : Math.Max(0, Income - Math.Max(0, Spending));
    }

    // Free homes in one building or proposal, at one rent per home.
    public sealed class HomeOption
    {
        public int Units;
        public double Rent;
    }

    public static class HomeMarket
    {
        // The game's rule: rent below income, unless the household is supported.
        public static bool Affordable(HomeSeeker seeker, double rent) => seeker.NeedsSupport || rent < seeker.Income;

        // Households take, in turn, the best-scoring home they can afford among those
        // still free, if it beats the home they have. Returns homes taken per option.
        public static int[] Project(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            Func<int, int, double> score) => Project(seekers, options, score, -1);

        // The same, with one option being priced: a household takes that one only at a
        // rent within its bid, where the others follow the game's rule.
        public static int[] Project(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            Func<int, int, double> score, int priced) => Project(seekers, options, score, priced, 0);

        // unitBills: what a household in the priced home pays for the home itself each
        // day besides rent (its share of upkeep and city fees), which comes off its bid.
        public static int[] Project(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            Func<int, int, double> score, int priced, double unitBills)
        {
            var taken = new int[options.Count];
            for (int h = 0; h < seekers.Count; h++)
            {
                var seeker = seekers[h];
                int best = -1;
                double bestScore = seeker.CurrentScore;
                for (int o = 0; o < options.Count; o++)
                {
                    if (taken[o] >= options[o].Units) continue;
                    bool within = o == priced && !seeker.NeedsSupport ? options[o].Rent < seeker.Bid - unitBills : Affordable(seeker, options[o].Rent);
                    if (!within) continue;
                    double s = score(h, o);
                    if (s > bestScore) { bestScore = s; best = o; }
                }
                if (best >= 0) taken[best]++;
            }
            return taken;
        }

        // The score each household ends up with after the projection: its new home's,
        // or the home it already had.
        public static double[] Outcomes(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            Func<int, int, double> score)
        {
            var taken = new int[options.Count];
            var result = new double[seekers.Count];
            for (int h = 0; h < seekers.Count; h++)
            {
                var seeker = seekers[h];
                int best = -1;
                double bestScore = seeker.CurrentScore;
                for (int o = 0; o < options.Count; o++)
                {
                    if (taken[o] >= options[o].Units || !Affordable(seeker, options[o].Rent)) continue;
                    double s = score(h, o);
                    if (s > bestScore) { bestScore = s; best = o; }
                }
                if (best >= 0) taken[best]++;
                result[h] = bestScore;
            }
            return result;
        }

        // A cheap fill price for one extra home: the highest rent any household would pay
        // for it, given that it must beat what that household gets anyway. Knock-on
        // moves are ignored, which is fair for a single home.
        public static double? SingleUnitFillPrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<double> outcomes,
            Func<int, double> scoreOfUnit, double maxRent) => SingleUnitFillPrice(seekers, outcomes, scoreOfUnit, maxRent, 0);

        public static double? SingleUnitFillPrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<double> outcomes,
            Func<int, double> scoreOfUnit, double maxRent, double unitBills)
        {
            double? best = null;
            for (int h = 0; h < seekers.Count; h++)
            {
                if (seekers[h].NeedsSupport || !(scoreOfUnit(h) > outcomes[h])) continue;
                double rent = Math.Min(maxRent, seekers[h].Bid - unitBills - 0.01);
                if (rent > 0 && (best == null || rent > best)) best = rent;
            }
            return best;
        }

        // The highest rent per home at which every home in the proposal would be taken
        // if it and everything under construction were finished now. Null if it would
        // not fill even at no rent. Supported households can pay any rent, so the
        // answer is capped at maxRent.
        public static double? FillPrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            int proposal, Func<int, int, double> score, double maxRent) => FillPrice(seekers, options, proposal, score, maxRent, 0);

        public static double? FillPrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            int proposal, Func<int, int, double> score, double maxRent, double unitBills)
        {
            var proposed = options[proposal];
            if (proposed.Units <= 0) return null;
            double original = proposed.Rent;
            try
            {
                bool Fills(double rent)
                {
                    proposed.Rent = rent;
                    return Project(seekers, options, score, proposal, unitBills)[proposal] >= proposed.Units;
                }
                // Rent must be within a household's bid, so the candidates sit just under each.
                var rents = new List<double> { 0, maxRent };
                foreach (var s in seekers)
                    if (!s.NeedsSupport && s.Bid - unitBills > 0) rents.Add(Math.Min(maxRent, Math.Max(0, s.Bid - unitBills - 0.01)));
                var candidates = rents.Distinct().OrderBy(r => r).ToList();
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
