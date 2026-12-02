using System;

namespace SpatialDemand.Core
{
    // What a household spends in a day apart from rent, by the game's own rules where
    // it has one.
    public static class HouseholdBudget
    {
        // The game stops a household shopping when it has less than this after rent.
        public const double ShoppingCushion = 1000;
        // Days a household is given to build that cushion up from what it has. A game
        // day stands for a month, so this is a year.
        public const double CushionDays = 12;

        // Shopping. A household holds a stock of goods counted in the money it paid for
        // them, and the game runs that stock down a fixed number of times a day at a
        // rate that rises with the household's wealth. So what it spends in shops in a
        // day is that rate, whatever the shops near it charge: dearer goods are bought
        // less often.
        public static double Shopping(double consumptionMultiplier, double consumptionPerCitizen, int members, int updatesPerDay) =>
            Math.Max(0, consumptionMultiplier * consumptionPerCitizen * Math.Max(0, members) * updatesPerDay);

        // What it puts by each day to reach the cushion; nothing once it has it.
        public static double Saving(double money) => Math.Max(0, ShoppingCushion - money) / CushionDays;

        // Everything apart from rent and the home's own bills.
        public static double Spending(double shopping, double otherSpending, double schoolFees, double money) =>
            Math.Max(0, shopping) + Math.Max(0, otherSpending) + Math.Max(0, schoolFees) + Saving(money);
    }
}
