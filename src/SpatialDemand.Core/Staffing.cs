using System;

namespace SpatialDemand.Core
{
    // What a workplace that does not exist yet would compete in for staff. Everything is
    // by education level, 0 (uneducated) to 4 (highly educated), as the game counts it.
    public sealed class StaffingInputs
    {
        // Jobs the workplace would offer.
        public int[] Jobs = new int[Staffing.Levels];
        // Residents out of work, by their education.
        public double[] Pool = new double[Staffing.Levels];
        // Free jobs at workplaces that already exist.
        public double[] CompetingJobs = new double[Staffing.Levels];
        // How reachable workers of that level are from the site, relative to the city's
        // existing workplaces: 1 is average, above 1 draws more than its share.
        public double[] Reach = { 1, 1, 1, 1, 1 };
        // Commuters the game would still let in from outside.
        public double CommuterRoom;
    }

    public sealed class StaffingResult
    {
        public double[] Residents = new double[Staffing.Levels];
        public double[] Commuters = new double[Staffing.Levels];

        public double At(int level) => Residents[level] + Commuters[level];

        public double Total
        {
            get { double t = 0; for (int i = 0; i < Staffing.Levels; i++) t += At(i); return t; }
        }

        public double CommuterTotal
        {
            get { double t = 0; for (int i = 0; i < Staffing.Levels; i++) t += Commuters[i]; return t; }
        }
    }

    // Expected staffing by the game's own hiring rules, without its route search:
    // a worker takes the best free job at or below their education, so jobs fill from
    // the top level down and unused workers carry to the level below. Where there are
    // more jobs than workers the pool is shared between this workplace and the free
    // jobs elsewhere, tilted by how reachable the site is. The game brings commuters in
    // from outside only for the top three levels.
    public static class Staffing
    {
        public const int Levels = 5;
        // The lowest level the game spawns commuters for.
        public const int LowestCommuterLevel = 2;

        public static StaffingResult Fill(StaffingInputs input)
        {
            var result = new StaffingResult();
            double carry = 0;
            double room = Math.Max(0, input.CommuterRoom);
            for (int level = Levels - 1; level >= 0; level--)
            {
                double supply = carry + Math.Max(0, input.Pool[level]);
                double ours = Math.Max(0, input.Jobs[level]);
                double theirs = Math.Max(0, input.CompetingJobs[level]);
                double reach = input.Reach != null && level < input.Reach.Length ? input.Reach[level] : 1;
                if (double.IsNaN(reach) || reach < 0) reach = 0;

                double weight = ours * reach;
                double share = weight + theirs > 0 ? weight / (weight + theirs) : 0;
                double mine = Math.Min(ours, supply * share);
                double others = Math.Min(theirs, supply - mine);
                double left = supply - mine - others;
                // Workers nobody else wanted still take the jobs here.
                double extra = Math.Min(ours - mine, left);
                mine += extra;
                left -= extra;
                result.Residents[level] = mine;
                carry = left;

                if (level >= LowestCommuterLevel && room > 0)
                {
                    double unfilledHere = ours - mine;
                    double unfilledElsewhere = theirs - others;
                    double unfilled = unfilledHere + unfilledElsewhere;
                    if (unfilledHere > 0 && unfilled > 0)
                    {
                        double arriving = Math.Min(unfilled, room);
                        double commuters = Math.Min(unfilledHere, arriving * unfilledHere / unfilled);
                        result.Commuters[level] = commuters;
                        room -= arriving;
                    }
                }
            }
            return result;
        }

        // What the staff would be paid per day at the given wage for each level.
        public static double WageBill(StaffingResult staffing, int[] wageByLevel)
        {
            double total = 0;
            for (int i = 0; i < Levels && i < wageByLevel.Length; i++) total += staffing.At(i) * wageByLevel[i];
            return total;
        }

        // The same with commuters paid at their own rate, as the game pays them.
        public static double WageBill(StaffingResult staffing, int[] wageByLevel, double commuterWageMultiplier)
        {
            double total = 0;
            for (int i = 0; i < Levels && i < wageByLevel.Length; i++)
                total += (staffing.Residents[i] + staffing.Commuters[i] * commuterWageMultiplier) * wageByLevel[i];
            return total;
        }
    }
}
