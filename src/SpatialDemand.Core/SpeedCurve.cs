using System;
using System.Collections.Generic;

namespace SpatialDemand.Core
{
    // The fastest trips seen, by straight-line distance: for the shortest a trip of a
    // given distance can take. The speed used for a distance is the top speed seen on
    // any trip of that distance or less (a curve that only rises with distance, since
    // a longer trip spends less of its time getting on and off the fast roads), with a
    // margin. Until enough trips are seen it is a speed nothing in the city reaches.
    public sealed class SpeedCurve
    {
        public const double Margin = 1.2;
        public const int MinTrips = 500;
        // Used before enough trips are seen, and the most the curve gives: 200 km/h in
        // metres per commute unit (about a second).
        public const double Fallback = 200 / 3.6;

        // The steps of the curve: each trip faster than every shorter one, by distance.
        // Speeds rise along the list.
        private readonly List<double> metresAt = new List<double>(), speedAt = new List<double>();
        // What the trip behind each step was, for the log.
        private readonly List<string?> aboutAt = new List<string?>();
        public long Trips { get; private set; }
        // Trips faster than the fallback speed: timed at next to nothing.
        public long Faster { get; private set; }
        public int Steps => metresAt.Count;
        // Counts every change to the steps, so a log can tell when they changed.
        public long Changes { get; private set; }

        public IEnumerable<(double Metres, double Speed, string? About)> StepList()
        {
            for (int i = 0; i < metresAt.Count; i++) yield return (metresAt[i], speedAt[i], aboutAt[i]);
        }

        // The index of the last step no longer than the distance, or -1.
        private int Last(double metres)
        {
            int i = metresAt.BinarySearch(metres);
            if (i < 0) i = ~i - 1;
            return i;
        }

        // Returns whether the trip made a step. The description is asked for only then.
        public bool Add(double metres, double units, Func<string>? about = null)
        {
            if (!(metres > 0) || !(units > 0) || double.IsInfinity(metres) || double.IsInfinity(units)) return false;
            Trips++;
            double speed = metres / units;
            if (speed > Fallback) Faster++;
            int at = Last(metres);
            if (at >= 0 && speedAt[at] >= speed) return false;
            // Replace a step at the same distance, and drop longer steps no faster.
            if (at >= 0 && metresAt[at] == metres) { metresAt.RemoveAt(at); speedAt.RemoveAt(at); aboutAt.RemoveAt(at); at--; }
            int end = at + 1;
            while (end < speedAt.Count && speedAt[end] <= speed) end++;
            metresAt.RemoveRange(at + 1, end - at - 1);
            speedAt.RemoveRange(at + 1, end - at - 1);
            aboutAt.RemoveRange(at + 1, end - at - 1);
            metresAt.Insert(at + 1, metres);
            speedAt.Insert(at + 1, speed);
            aboutAt.Insert(at + 1, about?.Invoke());
            Changes++;
            return true;
        }

        // The speed taken as the fastest a trip of this distance goes.
        public double Speed(double metres)
        {
            if (Trips < MinTrips) return Fallback;
            int at = Last(metres);
            return at >= 0 ? Math.Min(Fallback, speedAt[at] * Margin) : Fallback;
        }

        public double FloorUnits(double metres) => Math.Max(0, metres) / Speed(metres);
    }
}
