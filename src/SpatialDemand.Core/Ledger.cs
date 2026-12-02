using System;

namespace SpatialDemand.Core
{
    // What decides one company's money for a day, in the terms the game settles its
    // accounts in. Everything is per game day.
    public struct LedgerBasis
    {
        // Sells to customers at the retail price, where industry, offices and
        // extractors sell at the producer price.
        public bool Shop;
        // A shop that sells the product it buys, unchanged.
        public bool Resells;
        // Units sold, and units the staff could make or serve.
        public double Units, Capacity;
        // The product's price between businesses, and what retail adds to it.
        public double ProducerPrice, RetailMarkup;
        // The shop's price factor: the game charges less in an idle shop and more in a
        // busy one.
        public double PriceFactor;
        // A reselling shop adds its recorded stocking cost to what the customer pays.
        public double OwnAddOn;
        // The share of a shop's units bought by people who stopped on another trip. The
        // game settles those at the producer price, with no retail mark-up, no price
        // factor and no use of the shop's service.
        public double PassingShare;
        // Inputs for one unit of output at producer prices, and the add-on the sellers
        // of those inputs charge on top. A buyer's own trip is never billed.
        public double InputPerUnit, InputAddOnPerUnit;
        // Wages as paid (commuters at their own rate) and as the tax formula counts them.
        public double Wages, FormulaWages;
        public double Rent, Upkeep, Fees;
        public double TaxPercent;
    }

    public static class Ledger
    {
        // The game's price factor runs from 0.7 with the shop's service full to 1.3 with
        // it used up, and a shop stops building service between 80% and 100% full. So a
        // shop selling a share u of what it can serve settles at 1 - 0.2u full, a factor
        // of 0.7 + 0.12u. Past its capacity the service runs down; the factor is taken
        // to climb in a straight line to the game's 1.3 at twice capacity, which is an
        // assumption, not a rule read from the game.
        public static double PriceFactor(double demandOverCapacity)
        {
            double u = double.IsNaN(demandOverCapacity) ? 0 : Math.Max(0, demandOverCapacity);
            if (u <= 1) return 0.7 + 0.12 * u;
            return Math.Min(1.3, 0.82 + 0.48 * (u - 1));
        }

        // The money share of a building's upkeep that one renter pays in a day. The game
        // charges it 16 times a day in whole numbers: a quarter of each charge is owed
        // in materials, the rest is split between the renters.
        public static double Upkeep(int buildingUpkeepPerDay, int renters)
        {
            if (buildingUpkeepPerDay <= 0) return 0;
            int charge = buildingUpkeepPerDay / 16;
            int money = charge - charge / 4;
            return 16 * (money / Math.Max(1, renters));
        }

        // What the game taxes: a shop's retail markup on what it serves, and for anything
        // that makes its product, output at capacity times the margin per unit, less
        // wages, when that is positive.
        public static double TaxableIncome(LedgerBasis b)
        {
            double made = b.Shop && b.Resells ? 0
                : Math.Max(0, ((b.Shop ? b.ProducerPrice + b.RetailMarkup : b.ProducerPrice) - b.InputPerUnit) * b.Capacity - b.FormulaWages);
            double served = Math.Max(0, (1 - Passing(b)) * b.Units);
            if (b.Capacity > 0) served = Math.Min(served, b.Capacity);
            return (b.Shop ? b.RetailMarkup * served : 0) + made;
        }

        private static double Passing(LedgerBasis b) =>
            double.IsNaN(b.PassingShare) ? 0 : Math.Min(1, Math.Max(0, b.PassingShare));

        // What share of units must have sold at the producer price for takings per unit
        // to come out where they did, between the full retail price and the producer price.
        public static double PassingShare(double takingsPerUnit, double retailPerUnit, double producerPerUnit)
        {
            double span = retailPerUnit - producerPerUnit;
            if (!(span > 0) || double.IsNaN(takingsPerUnit)) return 0;
            return Math.Min(1, Math.Max(0, (retailPerUnit - takingsPerUnit) / span));
        }

        public static SiteQuote Day(LedgerBasis b)
        {
            double units = Math.Max(0, b.Units);
            double addOn = Math.Max(0, b.OwnAddOn);
            double passing = Passing(b);
            double price = b.Shop
                ? (1 - passing) * (b.ProducerPrice + b.RetailMarkup + addOn) * b.PriceFactor + passing * (b.ProducerPrice + addOn)
                : b.ProducerPrice;
            return new SiteQuote
            {
                Revenue = units * price,
                InputCost = units * (b.InputPerUnit + Math.Max(0, b.InputAddOnPerUnit)),
                Wages = b.Wages,
                Rent = b.Rent,
                Upkeep = b.Upkeep,
                Fees = b.Fees,
                Tax = Math.Max(0, b.TaxPercent) / 100.0 * TaxableIncome(b),
            };
        }
    }

    // A running comparison of what was predicted with what happened, for one group.
    public sealed class Comparison
    {
        public int Count;
        public double Predicted, Actual;

        public void Add(double predicted, double actual) { Count++; Predicted += predicted; Actual += actual; }

        // Actual as a share of predicted; not a number with nothing predicted.
        public double Ratio => Predicted != 0 ? Actual / Predicted : double.NaN;
    }
}
