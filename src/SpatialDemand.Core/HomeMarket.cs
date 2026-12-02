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
            Func<int, int, double> score)
        {
            var taken = new int[options.Count];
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
            Func<int, double> scoreOfUnit, double maxRent)
        {
            double? best = null;
            for (int h = 0; h < seekers.Count; h++)
            {
                if (!(scoreOfUnit(h) > outcomes[h])) continue;
                double rent = seekers[h].NeedsSupport ? maxRent : Math.Min(maxRent, seekers[h].Income - 0.01);
                if (rent > 0 && (best == null || rent > best)) best = rent;
            }
            return best;
        }

        // The highest rent per home at which every home in the proposal would be taken
        // if it and everything under construction were finished now. Null if it would
        // not fill even at no rent. Supported households can pay any rent, so the
        // answer is capped at maxRent.
        public static double? FillPrice(IReadOnlyList<HomeSeeker> seekers, IReadOnlyList<HomeOption> options,
            int proposal, Func<int, int, double> score, double maxRent)
        {
            var proposed = options[proposal];
            if (proposed.Units <= 0) return null;
            double original = proposed.Rent;
            try
            {
                bool Fills(double rent)
                {
                    proposed.Rent = rent;
                    return Project(seekers, options, score)[proposal] >= proposed.Units;
                }
                // Rent must be below income, so the candidates sit just under each income.
                var rents = new List<double> { 0, maxRent };
                foreach (var s in seekers)
                    if (!s.NeedsSupport && s.Income > 0) rents.Add(Math.Min(maxRent, Math.Max(0, s.Income - 0.01)));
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
