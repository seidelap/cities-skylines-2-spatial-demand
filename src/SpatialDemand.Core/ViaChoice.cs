using System;
using System.Collections.Generic;
using System.Linq;

namespace SpatialDemand.Core
{
    // Via points: a few places that many long trips pass through, so that a trip's time
    // could be had as the least of "home to the point" plus "the point to work" over
    // them. That is never shorter than the best route, and is the best route only where
    // that route passes one of the points, which is why the choice is by how many real
    // routes each point lies on.
    public static class ViaChoice
    {
        // Up to this many places, each chosen as the one on the most routes that pass
        // none chosen so far.
        public static List<T> Cover<T>(IReadOnlyList<ICollection<T>> routes, int count) where T : notnull
        {
            var chosen = new List<T>();
            var left = routes.ToList();
            while (chosen.Count < count && left.Count > 0)
            {
                var on = new Dictionary<T, int>();
                var order = new List<T>();
                foreach (var route in left)
                    foreach (var place in route)
                    {
                        if (!on.TryGetValue(place, out int n)) order.Add(place);
                        on[place] = n + 1;
                    }
                if (order.Count == 0) break;
                T best = order[0];
                foreach (var place in order) if (on[place] > on[best]) best = place;
                chosen.Add(best);
                left.RemoveAll(route => route.Contains(best));
            }
            return chosen;
        }

        // The share of routes that pass one of the first so many places.
        public static double Covered<T>(IReadOnlyList<ICollection<T>> routes, IReadOnlyList<T> places, int count) =>
            routes.Count == 0 ? 0 : routes.Count(route => places.Take(count).Any(route.Contains)) / (double)routes.Count;

        // A lower bound on a trip's cost from landmarks, by the triangle inequality: the
        // trip from a to b is at least what getting to b from a landmark costs beyond
        // getting to a, and at least what getting from a to the landmark costs beyond
        // getting there from b. Each list is one figure a landmark; NaN where no route.
        public static double LowerBound(IReadOnlyList<double> fromLandmarkToA, IReadOnlyList<double> fromLandmarkToB,
                                        IReadOnlyList<double> fromAToLandmark, IReadOnlyList<double> fromBToLandmark)
        {
            double best = 0;
            for (int l = 0; l < fromLandmarkToA.Count; l++)
            {
                double ahead = fromLandmarkToB[l] - fromLandmarkToA[l];
                double behind = fromAToLandmark[l] - fromBToLandmark[l];
                if (!double.IsNaN(ahead)) best = Math.Max(best, ahead);
                if (!double.IsNaN(behind)) best = Math.Max(best, behind);
            }
            return best;
        }

        // Finding the least of some values that each cost a search to know exactly, with
        // a lower and an upper bound on each known for free: the least upper bound is the
        // best so far; values are searched in order of their lower bounds until the next
        // lower bound shows nothing left can beat the best found by more than the
        // tolerance. Those named first are searched whatever their bounds. Returns how
        // many were searched and which was found best.
        public static (int searched, int found) Prune(IReadOnlyList<double> low, IReadOnlyList<double> high,
                                                      IReadOnlyList<double> exact, double tolerance, IReadOnlyCollection<int>? first = null)
        {
            double best = double.PositiveInfinity;
            int found = -1, searched = 0;
            var done = new HashSet<int>();
            void Search(int i)
            {
                if (!done.Add(i)) return;
                searched++;
                if (exact[i] < best) { best = exact[i]; found = i; }
            }
            if (first != null) foreach (int i in first) Search(i);
            double bound = best;
            for (int i = 0; i < high.Count; i++) if (high[i] < bound) bound = high[i];
            foreach (int i in Enumerable.Range(0, low.Count).OrderBy(i => low[i]))
            {
                if (done.Contains(i)) continue;
                double limit = Math.Min(best, bound) / (1 + Math.Max(0, tolerance));
                if (low[i] >= limit) break;
                Search(i);
            }
            // Should the best upper bound be one not searched, it is the answer's own
            // search that is missing: search it, as a real choice would.
            if (found < 0 || bound < best)
                for (int i = 0; i < high.Count; i++) if (high[i] == bound) { Search(i); break; }
            return (searched, found);
        }

        // The value this share of the way up the sorted values; NaN where there are none.
        public static double Percentile(IEnumerable<double> values, double share)
        {
            var sorted = values.OrderBy(v => v).ToList();
            if (sorted.Count == 0) return double.NaN;
            int i = (int)Math.Ceiling(Math.Min(1, Math.Max(0, share)) * sorted.Count) - 1;
            return sorted[Math.Max(0, i)];
        }
    }
}
