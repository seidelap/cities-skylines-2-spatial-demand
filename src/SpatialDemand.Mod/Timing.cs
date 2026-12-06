using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SpatialDemand.Mod
{
    // How long the mod's own work takes, so that a city too large for it shows up in
    // the log as figures and not only as a slow game. Each system adds the time of
    // its updates; about every 16,384 simulation frames one line says, for that
    // stretch, the time each took in all, how many updates, and its longest one.
    internal static class Timing
    {
        private sealed class Stat { public long Ticks, Longest; public int Calls; }
        private static readonly Dictionary<string, Stat> Stats = new Dictionary<string, Stat>();
        internal const string Part = "judging: ", Placing = "placing: ", LandValue = "land value check: ", Book = "business book: ";
        private static uint lastFrame;
        private static long lastStamp = Stopwatch.GetTimestamp();

        public static long Start() => Stopwatch.GetTimestamp();

        public static void Stop(string name, long started)
        {
            long ticks = Stopwatch.GetTimestamp() - started;
            if (!Stats.TryGetValue(name, out var s)) Stats[name] = s = new Stat();
            s.Ticks += ticks; s.Calls++;
            if (ticks > s.Longest) s.Longest = ticks;
        }

        private static bool IsPart(string name) =>
            name.StartsWith(Part) || name.StartsWith(Placing) || name.StartsWith(LandValue) || name.StartsWith(Book);

        public static void Report(uint frame)
        {
            if (unchecked(frame - lastFrame) < 16384) return;
            long now = Stopwatch.GetTimestamp();
            double seconds = (now - lastStamp) / (double)Stopwatch.Frequency, perMs = Stopwatch.Frequency / 1000.0;
            uint frames = unchecked(frame - lastFrame);
            bool first = lastFrame == 0;
            lastFrame = frame; lastStamp = now;
            if (Stats.Count == 0) return;
            // Names that start with "judging: ", "placing: ", "land value check: " or
            // "business book: " are parts of the time of other entries, shown so the
            // parts can be told apart, not added again.
            double total = Stats.Where(s => !IsPart(s.Key)).Sum(s => s.Value.Ticks) / perMs;
            if (!first)
                Mod.Log.Info($"timing over {frames} frames in {seconds:F0} s of play: the mod's work took {total:F0} ms in all ({(seconds > 0 ? total / (seconds * 10) : 0):F1}% of the time); " +
                             string.Join("; ", Stats.OrderByDescending(s => s.Value.Ticks).Select(s =>
                                 $"{s.Key} {s.Value.Ticks / perMs:F0} ms in {s.Value.Calls} updates, longest {s.Value.Longest / perMs:F1} ms")));
            Stats.Clear();
        }
    }
}
