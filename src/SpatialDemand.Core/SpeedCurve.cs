using System;

namespace SpatialDemand.Core
{
    // The fastest trips seen, by straight-line distance: for the shortest a trip of a
    // given distance can take. The speed used for a distance is the top speed seen on
    // any trip up to a little longer than it (a curve that only rises with distance,
    // since a longer trip spends less of its time getting on and off the fast roads),
    // with a margin. A distance's top speed is the fifth fastest of its trips, from 20
    // trips or more, so that a few odd ones (a trip timed at next to nothing) do not
    // set it. Until enough trips are seen it is a speed nothing in the city reaches.
    public sealed class SpeedCurve
    {
        public const double BinMetres = 250, Margin = 1.2;
        public const int Bins = 200, MinTrips = 500, Rank = 5, MinPerBin = 20;
        // Used before enough trips are seen, and the most the curve gives: 200 km/h in
        // metres per commute unit (about a second).
        public const double Fallback = 200 / 3.6;

        // The fastest few speeds in each bin, fastest first, and how many trips it has.
        private readonly double[,] top = new double[Bins, Rank];
        private readonly long[] count = new long[Bins];
        // The top speed over every bin up to each one.
        private readonly double[] upTo = new double[Bins];
        public long Trips { get; private set; }
        // Trips faster than the fallback speed: timed at next to nothing.
        public long Faster { get; private set; }

        private static int Bin(double metres) => Math.Min(Bins - 1, Math.Max(0, (int)(metres / BinMetres)));

        private double BinSpeed(int b) => count[b] >= MinPerBin ? top[b, Rank - 1] : 0;

        public void Add(double metres, double units)
        {
            if (!(metres > 0) || !(units > 0) || double.IsInfinity(metres) || double.IsInfinity(units)) return;
            Trips++;
            int b = Bin(metres);
            double speed = metres / units;
            if (speed > Fallback) Faster++;
            count[b]++;
            for (int k = 0; k < Rank; k++)
            {
                if (speed <= top[b, k]) continue;
                for (int j = Rank - 1; j > k; j--) top[b, j] = top[b, j - 1];
                top[b, k] = speed;
                break;
            }
            double running = b > 0 ? upTo[b - 1] : 0;
            for (int i = b; i < Bins; i++)
            {
                running = Math.Max(running, BinSpeed(i));
                if (upTo[i] == running && i > b) break;
                upTo[i] = running;
            }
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
