using System;
using System.Collections.Generic;
using System.Linq;
using SpatialDemand.Core;

internal static class ModelTests
{
    private static void Near(double expected, double actual, double tolerance = 1e-9)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    public static void Run(Action<string, Action> test)
    {
        test("each unit pulls its street by how far its rent is from what it could fetch", () =>
        {
            Assert.Equal(-1.0, MarketLandValue.UnitPull(false, 100, true, 900, 900));
            Assert.Equal(0.5, MarketLandValue.UnitPull(true, 100, true, 150, 80));
            Assert.Equal(1.0, MarketLandValue.UnitPull(true, 100, true, 5000, null));
            // Beside an empty unit of its use nobody needs one more, so no pull up.
            Assert.Equal(0.0, MarketLandValue.UnitPull(true, 100, false, 5000, 200));
            Assert.Equal(-0.25, MarketLandValue.UnitPull(true, 100, false, 5000, 75));
            Assert.Equal(-1.0, MarketLandValue.UnitPull(true, 100, true, 90, -400));
            Assert.Equal(0.0, MarketLandValue.UnitPull(true, 100, true, 90, 100));
        });

        test("a street moves by the rent-weighted average pull of its units", () =>
        {
            var rules = new LandValueRules();
            // Thirteen homes at rent 100 that would hold, one empty: a gentle fall, not a full step.
            var (down, step, _) = MarketLandValue.StepByPull(100, -100, 1400, 0, rules);
            Assert.Equal(LandValueStep.Down, step);
            Assert.True(Math.Abs(down - (100 - 5.0 / 14)) < 1e-9, $"got {down}");
            // One industrial tenant at rent 4000 short by half outweighs twenty homes at 100 pulling up in full.
            Assert.Equal(LandValueStep.Hold, MarketLandValue.StepByPull(100, 20 * 100 - 0.5 * 4000, 20 * 100 + 4000, 0, rules).step);
            Assert.Equal(LandValueStep.Up, MarketLandValue.StepByPull(100, 1400, 1400, 0, rules).step);
            Assert.Equal(105.0, MarketLandValue.StepByPull(100, 1400, 1400, 0, rules).value);
            Assert.Equal("units-under-construction", MarketLandValue.StepByPull(100, 1400, 1400, 3, rules).reason);
            Assert.Equal(LandValueStep.Down, MarketLandValue.StepByPull(100, -1400, 1400, 3, rules).step);
            Assert.Equal("no-units", MarketLandValue.StepByPull(100, 0, 0, 0, rules).reason);
            Assert.Equal("balanced", MarketLandValue.StepByPull(100, 10, 1400, 0, rules).reason);
            Assert.Equal("at-the-highest", MarketLandValue.StepByPull(300, 1400, 1400, 0, rules).reason);
        });

        test("a household's spending follows the game's consumption rate and a cushion", () =>
        {
            Assert.Equal(1.5 * 2 * 3 * 256, HouseholdBudget.Shopping(1.5, 2, 3, 256));
            Assert.Equal(0.0, HouseholdBudget.Saving(5000));
            Assert.Equal(1000.0 / 30, HouseholdBudget.Saving(0));
            Assert.Equal(900 + 100 + 50 + 10.0, HouseholdBudget.Spending(900, 100, 50, 700));
        });

        test("a home's own bills come off what a household offers for it", () =>
        {
            var seekers = new[] { new HomeSeeker { Income = 1000, Spending = 300 } };
            var price = HomeMarket.SingleUnitFillPrice(seekers, new[] { 0.0 }, h => 5, 9000, 150);
            Assert.True(price.HasValue && Math.Abs(price.Value - 549.99) < 1e-6, $"got {price}");
            var options = new[] { new HomeOption { Units = 1, Rent = 0 } };
            var fill = HomeMarket.FillPrice(seekers, options, 0, (h, o) => 1, 5000, 150);
            Assert.True(fill.HasValue && Math.Abs(fill.Value - 549.99) < 1e-6, $"got {fill}");
        });

        test("the strongest use that fills a street sets its value", () =>
        {
            var homes = new UseOnStreet { Units = 10, Occupied = 10, RentPerUnit = 100, FillPriceForOneMore = 400 };
            var industry = new UseOnStreet { Units = 2, Occupied = 2, RentPerUnit = 3000, FillPriceForOneMore = 2500 };
            var s = MarketLandValue.Strongest(new[] { homes, industry }, 0, 3);
            Assert.Equal(100.0, s.RentPerUnit);
            Assert.Equal(0, s.EmptyDays);
            Assert.Equal(LandValueStep.Up, MarketLandValue.Step(50, s, new LandValueRules()).step);
            // Industry priced out and empty beside full homes: the street holds or rises, it does not fall.
            industry.Occupied = 0;
            var t = MarketLandValue.Strongest(new[] { homes, industry }, 0, 9);
            Assert.Equal(LandValueStep.Up, MarketLandValue.Step(50, t, new LandValueRules()).step);
            homes.FillPriceForOneMore = 80;
            Assert.Equal(LandValueStep.Hold, MarketLandValue.Step(50, MarketLandValue.Strongest(new[] { homes, industry }, 0, 9), new LandValueRules()).step);
            Assert.True(MarketLandValue.Held(new[] { homes, industry }));
        });

        test("a street no use fills steps down", () =>
        {
            var homes = new UseOnStreet { Units = 10, Occupied = 7, RentPerUnit = 100 };
            var industry = new UseOnStreet { Units = 2, Occupied = 1, RentPerUnit = 3000 };
            var s = MarketLandValue.Strongest(new[] { homes, industry }, 0, 2);
            Assert.Equal(12, s.Units); Assert.Equal(8, s.Occupied);
            Assert.Equal(LandValueStep.Down, MarketLandValue.Step(50, s, new LandValueRules()).step);
            Assert.True(!MarketLandValue.Held(new[] { homes, industry }));
        });

        test("a building on a street another use holds must cover the street's rent", () =>
        {
            Assert.Equal(300.0, ConstructionGate.RentToCover(300, 2000, false));
            Assert.Equal(2000.0, ConstructionGate.RentToCover(300, 2000, true));
            Assert.Equal(300.0, ConstructionGate.RentToCover(300, 100, true));
        });

        test("a household's bid leaves room for its shopping, and a supported one does not bid", () =>
        {
            Assert.Equal(700.0, new HomeSeeker { Income = 1000, Spending = 300 }.Bid);
            Assert.Equal(0.0, new HomeSeeker { Income = 100, Spending = 300 }.Bid);
            Assert.Equal(0.0, new HomeSeeker { Income = 1000, NeedsSupport = true }.Bid);
            var seekers = new[] { new HomeSeeker { Income = 1000, Spending = 300 }, new HomeSeeker { Income = 5000, NeedsSupport = true } };
            var price = HomeMarket.SingleUnitFillPrice(seekers, new[] { 0.0, 0.0 }, h => 5, 9000);
            Assert.True(price.HasValue && Math.Abs(price.Value - 699.99) < 1e-6, $"got {price}");
        });

        test("a proposal's fill price stops at what its takers would offer", () =>
        {
            var seekers = new[] { new HomeSeeker { Income = 1000, Spending = 400 }, new HomeSeeker { Income = 800, Spending = 100 } };
            var options = new[] { new HomeOption { Units = 2, Rent = 0 } };
            var price = HomeMarket.FillPrice(seekers, options, 0, (h, o) => 1, 5000);
            Assert.True(price.HasValue && Math.Abs(price.Value - 599.99) < 1e-6, $"got {price}");
        });

        // Business sites
        test("expected customers share demand with nearby sellers and the newcomer", () =>
            Near(30, Commerce.ExpectedCustomers(90, 2, 0, 0, 0)));
        test("with no seller nearby, residents' purchases are the demand", () =>
            Near(50, Commerce.ExpectedCustomers(0, 0, 100, 0.5, 0)));
        test("shop space under construction takes a share", () =>
            Near(30, Commerce.ExpectedCustomers(60, 0, 0, 0, 1)));
        test("delivered input cost rises with nearby transport cost", () =>
            Near(150, Industry.DeliveredInputCost(100, 10, 5)));
        test("no inputs means no input cost", () => Near(0, Industry.DeliveredInputCost(0, 10, 5)));

        test("a site goes to the type that earns most there", () =>
        {
            // company 0 earns 10 at site 0, company 1 earns 20 at site 0 and 5 at site 1
            var m = new double[,] { { 10, -1 }, { 20, 5 } };
            var p = SiteMatching.Assign(m);
            Assert.Equal(1, p.Count);
            Assert.Equal(1, p[0].Company); Assert.Equal(0, p[0].Site);
        });
        test("each company gets its best free site; no negative placements", () =>
        {
            var m = new double[,] { { 10, 8 }, { 9, 3 }, { -5, -1 } };
            var p = SiteMatching.Assign(m).OrderBy(x => x.Company).ToList();
            Assert.Equal(2, p.Count);
            Assert.Equal(0, p[0].Company); Assert.Equal(0, p[0].Site);
            Assert.Equal(1, p[1].Company); Assert.Equal(1, p[1].Site);
            Assert.Equal(1, p.Count(x => x.Company == 0));
            Assert.True(p.All(x => x.Company != 2));
        });
        test("the placement cap is respected", () =>
            Assert.Equal(1, SiteMatching.Assign(new double[,] { { 3, 1 }, { 1, 3 } }, 1).Count));
        test("business fill price is the best bid net of each company's alternative", () =>
        {
            var price = SiteMatching.FillPrice(new[] { (100.0, 30.0), (80.0, -10.0), (20.0, 50.0) });
            Near(80, price!.Value);
        });
        test("no company with a positive bid means no business fill price", () =>
            Assert.True(SiteMatching.FillPrice(new[] { (10.0, 20.0) }) == null));

        // Homes
        HomeSeeker S(double income, double current = double.NegativeInfinity) => new HomeSeeker { Income = income, CurrentScore = current };
        test("households take the best home they can afford", () =>
        {
            var seekers = new[] { S(100), S(100) };
            var options = new List<HomeOption> { new HomeOption { Units = 1, Rent = 50 }, new HomeOption { Units = 5, Rent = 50 } };
            var taken = HomeMarket.Project(seekers, options, (h, o) => o == 0 ? 10 : 5);
            Assert.Equal(1, taken[0]); Assert.Equal(1, taken[1]);
        });
        test("a household does not move for a worse home", () =>
        {
            var taken = HomeMarket.Project(new[] { S(100, 20) }, new[] { new HomeOption { Units = 1, Rent = 10 } }, (h, o) => 5);
            Assert.Equal(0, taken[0]);
        });
        test("rent at or above income is unaffordable unless supported", () =>
        {
            Assert.True(!HomeMarket.Affordable(S(100), 100));
            Assert.True(HomeMarket.Affordable(new HomeSeeker { Income = 0, NeedsSupport = true }, 500));
        });
        test("fill price is the highest rent at which all proposed homes are taken", () =>
        {
            var seekers = new[] { S(300), S(200), S(100) };
            var options = new List<HomeOption> { new HomeOption { Units = 2, Rent = 0 } };
            var price = HomeMarket.FillPrice(seekers, options, 0, (h, o) => 1, 1000);
            Near(199.99, price!.Value, 1e-6);
            Near(0, options[0].Rent); // restored
        });
        test("homes under construction compete for the same seekers", () =>
        {
            var seekers = new[] { S(300), S(200) };
            // option 0 is better and under construction; option 1 is the proposal
            var options = new List<HomeOption> { new HomeOption { Units = 1, Rent = 10 }, new HomeOption { Units = 1, Rent = 0 } };
            var price = HomeMarket.FillPrice(seekers, options, 1, (h, o) => o == 0 ? 10 : 5, 1000);
            Near(199.99, price!.Value, 1e-6);
        });
        test("no fill price when too few seekers want the proposal", () =>
        {
            var options = new List<HomeOption> { new HomeOption { Units = 3 } };
            Assert.True(HomeMarket.FillPrice(new[] { S(100) }, options, 0, (h, o) => 1, 1000) == null);
        });
        test("supported households cap the fill price at the maximum", () =>
        {
            var options = new List<HomeOption> { new HomeOption { Units = 1 } };
            var price = HomeMarket.FillPrice(new[] { new HomeSeeker { NeedsSupport = true } }, options, 0, (h, o) => 1, 400);
            Near(400, price!.Value);
        });

        test("outcomes keep the current home's score when nothing better is free", () =>
        {
            var seekers = new[] { S(100, 7), S(100) };
            var options = new List<HomeOption> { new HomeOption { Units = 1, Rent = 10 } };
            var outcomes = HomeMarket.Outcomes(seekers, options, (h, o) => 9);
            Near(9, outcomes[0]); Assert.True(double.IsNegativeInfinity(outcomes[1]));
        });
        test("one extra home goes to the richest household that prefers it", () =>
        {
            var seekers = new[] { S(300, 10), S(200, 0) };
            var price = HomeMarket.SingleUnitFillPrice(seekers, new[] { 10.0, 0.0 }, h => 5, 1000);
            Near(199.99, price!.Value, 1e-6);
            Assert.True(HomeMarket.SingleUnitFillPrice(seekers, new[] { 10.0, 6.0 }, h => 5, 1000) == null);
        });

        // Market land value
        var rules = new LandValueRules { StepFraction = 0.1, MinimumStep = 1, Min = 0, Max = 100, EmptyDaysBeforeStepDown = 1 };
        test("empty units step land value down", () =>
        {
            var r = MarketLandValue.Step(50, new StreetState { Units = 10, Occupied = 8, EmptyDays = 1 }, rules);
            Near(45, r.value); Assert.Equal(LandValueStep.Down, r.step);
        });
        test("a unit empty only since the last check does not step down yet", () =>
            Assert.Equal(LandValueStep.Hold, MarketLandValue.Step(50, new StreetState { Units = 10, Occupied = 8, EmptyDays = 0 }, rules).step));
        test("a full street with a higher bid steps up", () =>
        {
            var r = MarketLandValue.Step(50, new StreetState { Units = 10, Occupied = 10, RentPerUnit = 100, FillPriceForOneMore = 120 }, rules);
            Near(55, r.value); Assert.Equal(LandValueStep.Up, r.step);
        });
        test("a full street with no higher bid holds", () =>
            Assert.Equal(LandValueStep.Hold, MarketLandValue.Step(50, new StreetState { Units = 10, Occupied = 10, RentPerUnit = 100, FillPriceForOneMore = 90 }, rules).step));
        test("construction on the street blocks a step up until it fills", () =>
            Assert.Equal(LandValueStep.Hold, MarketLandValue.Step(50, new StreetState { Units = 10, Occupied = 10, UnderConstruction = 4, RentPerUnit = 100, FillPriceForOneMore = 500 }, rules).step));
        test("steps respect the bounds and a minimum size", () =>
        {
            Near(100, MarketLandValue.Step(99.5, new StreetState { Units = 1, Occupied = 1, RentPerUnit = 1, FillPriceForOneMore = 2 }, rules).value);
            Near(0, MarketLandValue.Step(0.4, new StreetState { Units = 1, Occupied = 0, EmptyDays = 3 }, rules).value);
            Near(1, MarketLandValue.Step(2, new StreetState { Units = 1, Occupied = 0, EmptyDays = 3 }, rules).value);
        });
        test("a street with no units holds", () =>
            Assert.Equal(LandValueStep.Hold, MarketLandValue.Step(30, new StreetState(), rules).step));
        test("a new street starts at its neighbours' average", () =>
        {
            Near(20, MarketLandValue.Start(new[] { 10.0, 30.0 }, 5));
            Near(5, MarketLandValue.Start(new double[0], 5));
        });

        // Construction and display
        test("build only when the fill price covers the floor rent", () =>
        {
            Assert.True(ConstructionGate.Decide(120, 100).build);
            Assert.True(!ConstructionGate.Decide(80, 100).build);
            Assert.Equal("would-not-fill", ConstructionGate.Decide(null, 100).reason);
        });
        test("demand tally keeps a rolling share per kind", () =>
        {
            var t = new DemandTally(2);
            Assert.True(t.Share("residential") == null);
            t.Add("residential", true); t.Add("residential", false); t.Add("residential", false);
            Near(0, t.Share("residential")!.Value);
            Assert.Equal(2, t.Count("residential"));
        });
        test("a cleared demand tally has judged nothing", () =>
        {
            var t = new DemandTally(5);
            t.Add("office", true);
            t.Clear();
            Assert.True(t.Share("office") == null);
            Assert.Equal(0, t.Count("office"));
        });
        test("a street keeps its own value when a city is first seen", () =>
            Near(42, MarketLandValue.StartFor(true, 42, 90, new[] { 10.0, 20.0 })));
        test("a piece of a split or replaced street keeps that street's value", () =>
            Near(90, MarketLandValue.StartFor(false, 42, 90, new[] { 10.0, 20.0 })));
        test("any other new street starts at its neighbours' average, or its own value with none", () =>
        {
            Near(15, MarketLandValue.StartFor(false, 42, null, new[] { 10.0, 20.0 }));
            Near(42, MarketLandValue.StartFor(false, 42, null, new double[0]));
        });
    }
}
