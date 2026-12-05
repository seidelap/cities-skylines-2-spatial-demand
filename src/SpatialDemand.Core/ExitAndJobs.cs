using System;
using System.Collections.Generic;

namespace SpatialDemand.Core
{
    // Business move-out by fit. The game removes a company once its worth (money and
    // stock) has stayed below a fixed -5,000,000 for a quarter of a day. Here the limit
    // is the company's own prospects: a year of the profit it is expected to make
    // there, or of the profit it has made, whichever is more. That limit shrinks by how
    // poor a fit the company is for its premises, compared with the best type the city
    // has that could be there. A company that is not expected to make money, has not
    // been making money and has no money left goes; nothing keeps it on as a zombie.
    public static class CompanyExit
    {
        // A game day stands for a month.
        public const double DaysPerYear = 12;

        // How well a company does at its premises, from 0 to 1, against the best type
        // that could be there. Where nothing would do better, or nothing would make
        // money there at all, it is as good a fit as there is.
        public static double Fit(double ownDaily, double bestDaily)
        {
            if (double.IsNaN(bestDaily) || bestDaily <= 0 || ownDaily >= bestDaily) return 1;
            return Math.Max(0, ownDaily) / bestDaily;
        }

        // The worth below which the company leaves (zero or less). Expected profit is a
        // day's, after rent; the actual one is the rolling year's.
        public static double Limit(double expectedDaily, double actualYear, double bestDaily)
        {
            double expected = double.IsNaN(expectedDaily) ? 0 : expectedDaily;
            double actual = double.IsNaN(actualYear) ? 0 : actualYear;
            double year = Math.Max(0, Math.Max(DaysPerYear * expected, actual));
            double fit = Fit(Math.Max(expected, actual / DaysPerYear), bestDaily);
            return -fit * year;
        }

        // A rolling year of profit from a day's profit seen after a number of days: an
        // average that forgets with a time constant of a year, scaled to a year.
        public static double Roll(double yearSoFar, double daily, double daysSince, bool first)
        {
            if (first || double.IsNaN(yearSoFar)) return DaysPerYear * daily;
            double keep = Math.Exp(-Math.Max(0, daysSince) / DaysPerYear);
            return yearSoFar * keep + DaysPerYear * daily * (1 - keep);
        }

        // Below its limit for long enough, as the game asks of its own: a quarter day.
        public static bool BelowLongEnough(uint now, uint belowSince, uint frames) =>
            unchecked(now - belowSince) >= frames;
    }

    // Job choice by pay and commute. A person in work, or looking for it, compares
    // every job open to them nearby, the one they have, and not working at all, by the
    // household's wellbeing from money: what the household would have left a day after
    // its home, each person's share, with the time spent commuting counted as money at
    // a share of the job's hourly pay.
    public sealed class JobOption
    {
        // Pay a day after income tax, with any premium and the share of the company's
        // payout to its workers. Zero for not working, which may bring a benefit.
        public double NetPay;
        // One way, in hours.
        public double CommuteHours;
        // What an hour of the job pays, for valuing the time spent commuting.
        public double HourlyPay;
    }

    public static class JobChoice
    {
        // The game counts a commute in units where 60 of them are a frame, and a day has
        // 262,144 frames.
        public static double CommuteHours(double gameCommuteTime) => Math.Max(0, gameCommuteTime) * 60.0 * 24.0 / 262144.0;

        // The shortest a trip can take: its straight-line distance at the highest speed
        // limit of any road or track in the city (metres a commute unit), plus a fifth for
        // the short links the game times at next to nothing. 200 km/h until that is read.
        public const double HighwayMargin = 1.2;
        public const double FallbackSpeed = 200 / 3.6;
        public static double FloorUnits(double metres, double fastestLimit) =>
            Math.Max(0, metres) / ((fastestLimit > 0 ? fastestLimit : FallbackSpeed) * HighwayMargin);

        // What the game pays a worker after income tax: tax only on what is above the
        // minimum earnings.
        public static double NetWage(double wage, double minimumEarnings, double taxPercent) =>
            wage - Math.Max(0, wage - minimumEarnings) * taxPercent / 100.0;

        // A commute of this many hours one way costs twice what the time alone would;
        // the cost grows with the square of the time beyond that, so that a very long
        // commute is not bought by a little more pay.
        public const double ComfortHours = 1;

        public static double CommuteCost(JobOption option, double valueShare)
        {
            double h = option.CommuteHours;
            return Math.Max(0, valueShare) * 2 * h * (1 + h / ComfortHours) * Math.Max(0, option.HourlyPay);
        }

        // A rolling average that forgets with a time constant of a day.
        public static double Smooth(double average, double value, double daysSince, bool first)
        {
            if (first || double.IsNaN(average)) return value;
            double keep = Math.Exp(-Math.Max(0, daysSince));
            return average * keep + value * (1 - keep);
        }

        // A person in work looks at jobs every few game days, and not at all for a year
        // after a change of job (a game day stands for a month). Someone out of work
        // looks every day.
        public const double CheckDays = 3, CheckDaysNotWorking = 1, CooldownDays = 12;

        // Commutes are timed on the morning's traffic: the search slows each road by the
        // traffic at the hour it runs, so every trip is searched in the same hours, the
        // two game hours before the day shift starts. Times of day run from 0 to 1.
        public const double RushHours = 2;

        public static bool RushHour(double timeOfDay, double workDayStart)
        {
            double before = workDayStart - timeOfDay;
            before -= Math.Floor(before);
            return before <= RushHours / 24;
        }

        // Whether fewer than this many game days have passed, across a frame counter wrap.
        public static bool Within(uint now, uint since, double days, uint framesPerDay) =>
            unchecked(now - since) < days * framesPerDay;

        // Changing jobs takes the same reluctance as moving home: the home market's stay
        // bonus is 20 points of the home score, which the game weights ten to a point of
        // wellbeing, so two points of wellbeing.
        public static double SwitchPenalty(HomeValuation valuation) => valuation.StayBonus / Math.Max(1e-9, valuation.Weight);

        // The unemployment benefit a day, averaged over the period a choice is made for:
        // it is paid only for the days a person has left of it.
        public static double AverageBenefit(double benefitPerDay, double daysLeft, double horizonDays) =>
            horizonDays <= 0 ? benefitPerDay : benefitPerDay * Math.Min(Math.Max(0, daysLeft), horizonDays) / horizonDays;

        // Where the game's wellbeing curve has flattened, more spare money still counts
        // a little, so that options are not tied; well under the reluctance to change.
        public const double SpareTieBreak = 1e-5;

        // Each person's spare money a day with this option.
        public static double Spare(JobOption option, double otherIncome, double homeCost, int householdSize, double valueShare) =>
            Math.Max(0, otherIncome + option.NetPay - Math.Max(0, homeCost) - CommuteCost(option, valueShare)) / Math.Max(1, householdSize);

        // The option to take: the best by score, unless it beats the current one by no
        // more than the reluctance to change, so that two nearly equal jobs do not swap
        // people back and forth.
        public static int Choose(IReadOnlyList<double> scores, int current, double reluctance)
        {
            int best = current;
            double top = current >= 0 && current < scores.Count ? scores[current] + Math.Max(0, reluctance) : double.NegativeInfinity;
            for (int i = 0; i < scores.Count; i++)
            {
                if (i == current || double.IsNaN(scores[i])) continue;
                if (scores[i] > top) { top = scores[i]; best = i; }
            }
            return best;
        }

        // The score another option has to beat to be chosen: the current one's with the
        // reluctance to change, or the best other one's, whichever is more.
        public static double Threshold(IReadOnlyList<double> scores, int current, double reluctance)
        {
            double top = current >= 0 && current < scores.Count && !double.IsNaN(scores[current]) ? scores[current] + Math.Max(0, reluctance) : double.NegativeInfinity;
            for (int i = 0; i < scores.Count; i++)
                if (i != current && !double.IsNaN(scores[i]) && scores[i] > top) top = scores[i];
            return top;
        }

        // The longest commute, in units, at which an option still scores above the
        // threshold, given its score falls as the commute grows; searched between the
        // shortest it can be and the longest searched for. NaN where it cannot beat the
        // threshold at all. A route found within this time is all a search has to find.
        public static double BreakEven(Func<double, double> scoreAtUnits, double threshold, double low, double high)
        {
            if (!(scoreAtUnits(low) > threshold)) return double.NaN;
            if (high <= low || scoreAtUnits(high) > threshold) return Math.Max(low, high);
            for (int i = 0; i < 40 && high - low > 0.5; i++)
            {
                double mid = (low + high) / 2;
                if (scoreAtUnits(mid) > threshold) low = mid; else high = mid;
            }
            return high;
        }
    }
}
