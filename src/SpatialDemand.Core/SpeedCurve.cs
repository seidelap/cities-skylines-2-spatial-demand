using System;

namespace SpatialDemand.Core
{
    // The fastest trips seen, by straight-line distance: for the shortest a trip of a
    // given distance can take. The speed used for a distance is the top speed seen on
    // any trip up to a little longer than it (a curve that only rises with distance,
    // since a longer trip spends less of its time getting on and off the fast roads),
    // with a margin. Until enough trips are seen it is a speed nothing in the city reaches.
    public sealed class SpeedCurve
    {
        public const double BinMetres = 250, Margin = 1.2;
        public const int Bins = 200, MinTrips = 500;
        // Used before enough trips are seen, and the most the curve gives: 200 km/h in
        // metres per commute unit (about a second).
        public const double Fallback = 200 / 3.6;

        // The top speed over every bin up to each one.
        private readonly double[] upTo = new double[Bins];
        public long Trips { get; private set; }
        // Trips faster than the fallback speed: timed at next to nothing.
        public long Faster { get; private set; }

        private static int Bin(double metres) => Math.Min(Bins - 1, Math.Max(0, (int)(metres / BinMetres)));

        public void Add(double metres, double units)
        {
            if (!(metres > 0) || !(units > 0) || double.IsInfinity(metres) || double.IsInfinity(units)) return;
            Trips++;
            double speed = metres / units;
            if (speed > Fallback) Faster++;
            for (int i = Bin(metres); i < Bins && upTo[i] < speed; i++) upTo[i] = speed;
        }

        // The speed taken as the fastest a trip of this distance goes.
        public double Speed(double metres)
        {
            if (Trips < MinTrips) return Fallback;
            double seen = upTo[Math.Min(Bins - 1, Bin(metres) + 1)];
            return seen > 0 ? Math.Min(Fallback, seen * Margin) : Fallback;
        }

        public double FloorUnits(double metres) => Math.Max(0, metres) / Speed(metres);
    }
}
