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
