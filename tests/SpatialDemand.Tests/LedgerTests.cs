using System;
using SpatialDemand.Core;

internal static class LedgerTests
{
    private static void Near(double expected, double actual, double tolerance = 1e-9)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    public static void Run(Action<string, Action> test)
    {
        test("a shop's price factor runs from idle to capacity to drained", () =>
        {
            Near(0.7, Ledger.PriceFactor(0));
            Near(0.76, Ledger.PriceFactor(0.5));
            Near(0.82, Ledger.PriceFactor(1));
            Near(1.06, Ledger.PriceFactor(1.5));
            Near(1.3, Ledger.PriceFactor(2));
            Near(1.3, Ledger.PriceFactor(9));
            Near(0.7, Ledger.PriceFactor(double.NaN));
        });

        test("upkeep follows the game's whole-number charges", () =>
        {
            // 1000 a day: 62 a charge, 15 of it in materials, 47 in money.
            Near(16 * 47, Ledger.Upkeep(1000, 1));
            Near(16 * 23, Ledger.Upkeep(1000, 2));
            Near(0, Ledger.Upkeep(0, 1));
            Near(16 * 47, Ledger.Upkeep(1000, 0));
        });

        test("industry sells at the producer price and pays only the seller's add-on", () =>
        {
            var q = Ledger.Day(new LedgerBasis
            {
                Units = 100, Capacity = 100, ProducerPrice = 50, RetailMarkup = 20, PriceFactor = 1.3, OwnAddOn = 9,
                InputPerUnit = 30, InputAddOnPerUnit = 2, Wages = 500, FormulaWages = 400, Rent = 100, Upkeep = 40, Fees = 10, TaxPercent = 10,
            });
            Near(5000, q.Revenue);
            Near(3200, q.InputCost);
            Near(0.10 * ((50 - 30) * 100 - 400), q.Tax);
            Near(5000 - 3200 - 500 - 40 - 10 - 160, q.Gross);
            Near(q.Gross - 100, q.Margin);
        });

        test("a reselling shop passes its stocking cost on, times its price factor", () =>
        {
            var q = Ledger.Day(new LedgerBasis
            {
                Shop = true, Resells = true, Units = 100, Capacity = 200, ProducerPrice = 50, RetailMarkup = 20, PriceFactor = 0.76, OwnAddOn = 10,
                InputPerUnit = 50, InputAddOnPerUnit = 4, Wages = 300, FormulaWages = 300, TaxPercent = 10,
            });
            Near(100 * 80 * 0.76, q.Revenue);
            Near(100 * 54, q.InputCost);
            Near(0.10 * 20 * 100, q.Tax);
        });

        test("units bought in passing sell at the producer price and are not taxed as service", () =>
        {
            var b = new LedgerBasis
            {
                Shop = true, Resells = true, Units = 100, Capacity = 200, ProducerPrice = 50, RetailMarkup = 20, PriceFactor = 1.2, OwnAddOn = 5,
                PassingShare = 0.25, InputPerUnit = 50, TaxPercent = 10,
            };
            var q = Ledger.Day(b);
            Near(75 * 75 * 1.2 + 25 * 55, q.Revenue);
            Near(0.10 * 20 * 75, q.Tax);
            Near(0.25, Ledger.PassingShare(75 * 0.75 * 1.2 + 55 * 0.25, 75 * 1.2, 55), 1e-9);
            Near(0, Ledger.PassingShare(100, 90, 55));
            Near(1, Ledger.PassingShare(40, 90, 55));
        });

        test("a shop that makes its product is taxed on the markup and on what it makes", () =>
        {
            var b = new LedgerBasis
            {
                Shop = true, Units = 50, Capacity = 80, ProducerPrice = 40, RetailMarkup = 30, PriceFactor = 1,
                InputPerUnit = 25, Wages = 1000, FormulaWages = 1000, TaxPercent = 20,
            };
            Near(30 * 50 + ((70 - 25) * 80 - 1000), Ledger.TaxableIncome(b));
        });

        test("a company whose formula profit is negative pays no tax on it", () =>
        {
            var b = new LedgerBasis { Units = 10, Capacity = 10, ProducerPrice = 20, InputPerUnit = 15, FormulaWages = 500, TaxPercent = 15 };
            Near(0, Ledger.Day(b).Tax);
        });

        test("commuters are paid at their own rate", () =>
        {
            var staff = new StaffingResult();
            staff.Residents[2] = 3; staff.Commuters[2] = 2;
            var wages = new[] { 100, 200, 300, 400, 500 };
            Near(1500, Staffing.WageBill(staff, wages));
            Near(900 + 2 * 300 * 0.5, Staffing.WageBill(staff, wages, 0.5));
        });

        test("a comparison reports actual as a share of predicted", () =>
        {
            var c = new Comparison();
            c.Add(100, 90); c.Add(300, 330);
            Assert.Equal(2, c.Count);
            Near(1.05, c.Ratio);
            Assert.True(double.IsNaN(new Comparison().Ratio));
        });
    }
}
