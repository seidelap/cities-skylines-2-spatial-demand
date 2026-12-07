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

        test("a full home street goes half the way, as a ratio of rents, toward its Nth highest bid", () =>
        {
            // Five homes, six bids: the fifth highest, 4 times the rent, clears the street.
            Assert.Equal(4.0, MarketLandValue.ClearingBid(new[] { 20.0, 9, 6, 5, 4, 1.5 }, 5));
            Assert.True(MarketLandValue.ClearingBid(new[] { 20.0, 9 }, 5) == null);
            // Rent 100 + 2 x land value; at land value 50 the rent is 200. Clearing at 800,
            // half the way as a ratio is 400, which is land value 150.
            Near(150, MarketLandValue.TowardClearing(50, 200, 800, 100, 2, 10000));
            // The next check, from a rent of 400, goes to 566: it closes in, never past.
            Near((400 * Math.Sqrt(2) - 100) / 2, MarketLandValue.TowardClearing(150, 400, 800, 100, 2, 10000));
            Near(50, MarketLandValue.TowardClearing(50, 200, 150, 100, 2, 10000));
            Near(120, MarketLandValue.TowardClearing(50, 200, 800, 100, 2, 120));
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
        // No wellbeing from spare income: a household offers all the game lets it pay.
        var plain = new HomeValuation { StayBonus = 0 };
        // Wellbeing from -40 with nothing to spare to +40 at 800 a person, a point for every 10.
        var felt = new HomeValuation { Wellbeing = spare => spare / 10 - 40, StayBonus = 0, OutsideHappiness = 30 };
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
        test("a home is worth its score plus the wellbeing of what its cost leaves each person", () =>
        {
            var two = new HomeSeeker { Income = 1000, Size = 2 };
            Near(50, felt.Total(two, 50, 200));            // 400 a person: no wellbeing either way
            Near(50 - 400, felt.Total(two, 50, 1000));     // nothing left: the game's lowest
            Near(50 + 400, felt.Total(new HomeSeeker { Income = 5000 }, 50, 0)); // held at the game's highest
        });
        test("a household offers the rent at which a better home stops being better", () =>
        {
            // It has a home scoring 0 that costs 200 and leaves it 800: worth 400 to it.
            var seeker = new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 200 };
            double has = felt.Total(seeker, 0, 200);
            // A home scoring 100 more is worth 100 more rent, at a point of wellbeing for every 10.
            Near(300, felt.Bid(seeker, 100, 0, has, 5000)!.Value, 1e-6);
            // The home's own bills come off the offer.
            Near(250, felt.Bid(seeker, 100, 50, has, 5000)!.Value, 1e-6);
            // A home that is no better even free gets no offer.
            Assert.True(felt.Bid(seeker, -200, 0, has, 5000) == null);
            // A richer household keeps the game's highest wellbeing over a wide range of rents and offers more.
            var rich = new HomeSeeker { Income = 3000, CurrentScore = 0, CurrentCost = 200 };
            Near(2300, felt.Bid(rich, 100, 0, felt.Total(rich, 0, 200), 5000)!.Value, 1e-6);
        });
        test("a household bids on every full street it would rather live on at the rent there now", () =>
        {
            // It has a home scoring 0 that costs 200 and leaves it 800: worth 400 to it.
            var seekers = new[] { new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 200 } };
            var outcomes = HomeMarket.Settle(seekers, new List<HomeOption>(), (h, o) => 0);
            var references = HomeMarket.References(seekers, outcomes, felt, null);
            Near(400, references[0]!.Value);
            var targets = new[]
            {
                new HomeTarget { Rent = 100 },  // scores 100: worth 500 now, up to a rent of 300
                new HomeTarget { Rent = 100 },  // scores 50: worth 450 now, up to 250
                new HomeTarget { Rent = 280 },  // scores 50 but already dearer than 250: worth 370, no bid
                new HomeTarget { Rent = 100 },  // scores below its own home: the game would not move it
            };
            double[] scores = { 100, 50, 50, -10 };
            var bids = HomeMarket.Bids(seekers, outcomes, references, targets, (h, t) => scores[t], felt, 5000);
            Near(300, bids[0].Single(), 1e-6);
            Near(250, bids[1].Single(), 1e-6);
            Assert.Equal(0, bids[2].Count);
            Assert.Equal(0, bids[3].Count);
            // Starting the search from a rent known to be worth it gives the same bid.
            Near(300, felt.Bid(seekers[0], 100, 0, 400, 5000, 100)!.Value, 1e-6);
        });
        test("bids that each stand for several households clear a street at its Nth household", () =>
        {
            var bids = new MarketLandValue.WeightedBids();
            bids.Add(2.0, 1.5); bids.Add(5.0, 1.5); bids.Add(3.0, 1.5);
            Near(4.5, bids.Households);
            // Highest first: 5 stands for households 1 and 1.5, 3 for up to 3, 2 for up to 4.5.
            Near(5.0, bids.At(0)!.Value);
            Near(3.0, bids.At(1)!.Value);
            Near(3.0, bids.Clearing(3)!.Value);
            Near(2.0, bids.Clearing(4)!.Value);
            Assert.True(bids.Clearing(5) == null);
            // Gathered over three looks, each stood for a third as many.
            bids.Scale(1 / 3.0);
            Near(3.0, bids.Clearing(1)!.Value);
            Assert.True(bids.Clearing(2) == null);
            // Trimming keeps the highest that count for enough households, and the count of all.
            var many = new MarketLandValue.WeightedBids();
            for (int i = 1; i <= 10; i++) many.Add(i, 1);
            many.Trim(3);
            Assert.Equal(3, many.Kept);
            Near(8, many.Clearing(3)!.Value);
            Near(10, many.Households);
        });
        test("no offer is more than income leaves after the home's bills, and a supported household offers nothing", () =>
        {
            Near(900, plain.Bid(new HomeSeeker { Income = 1000, Size = 2 }, 5, 100, null, 5000)!.Value);
            Assert.True(plain.Bid(new HomeSeeker { Income = 80, Size = 2 }, 5, 100, null, 5000) == null);
            Assert.True(plain.Bid(new HomeSeeker { Income = 9000, NeedsSupport = true }, 5, 0, null, 5000) == null);
            Near(700, plain.Bid(new HomeSeeker { Income = 9000 }, 5, 0, null, 700)!.Value);
        });
        test("a household bids up to the rent at which it would be as happy in that home as outside the city", () =>
        {
            // It pays 500 of its 1,000 for a home scoring 0: wellbeing 10 from what is left, so the
            // home is worth 100 to it. It is at happiness 35 and the world outside offers 30 here:
            // five points to spare, each worth twenty points of a home's worth.
            var tenant = new HomeSeeker { Income = 1000, Happiness = 35, CurrentScore = 0, CurrentCost = 500 };
            Near(0, felt.LeaveWorth(tenant, null)!.Value);
            // A home no better than its own may cost it 600 before it would rather be outside.
            Near(600, felt.Bid(tenant, 0, 0, felt.LeaveWorth(tenant, null), 5000)!.Value, 1e-6);
            // A better home makes it happier, so it may cost more: what counts is how happy
            // the household would be there, not how happy it is now.
            Near(700, felt.Bid(tenant, 100, 0, felt.LeaveWorth(tenant, null), 5000)!.Value, 1e-6);
            // A household less happy than outside today still bids, for a home that would lift it.
            var unhappy = new HomeSeeker { Income = 1000, Happiness = 25, CurrentScore = 0, CurrentCost = 500 };
            Near(200, felt.LeaveWorth(unhappy, null)!.Value);
            Near(500, felt.Bid(unhappy, 100, 0, felt.LeaveWorth(unhappy, null), 5000)!.Value, 1e-6);
            Assert.True(felt.Bid(unhappy, -500, 0, felt.LeaveWorth(unhappy, null), 5000) == null);
            // A household with a home is reluctant to move: a stay bonus of 20 score points is one
            // point of happiness, so it puts up with a home worth 20 less before leaving.
            var reluctant = new HomeValuation { Wellbeing = spare => spare / 10 - 40, StayBonus = 20, OutsideHappiness = 30 };
            Near(29, reluctant.LeaveHappiness(tenant));
            Near(-20, reluctant.LeaveWorth(tenant, null)!.Value);
            // One with no home yet is taken to be as happy as the average resident is with a home
            // worth what theirs is: residents at happiness 40 with homes worth 300, outside at 30.
            var residents = new ResidentAnchor { Happiness = 40, Worth = 300 };
            var newcomer = new HomeSeeker { Income = 1000, Happiness = 12 };
            Near(100, felt.LeaveWorth(newcomer, residents)!.Value);
            Near(30, reluctant.LeaveHappiness(newcomer));
            Near(550, felt.Bid(newcomer, 50, 0, felt.LeaveWorth(newcomer, residents), 5000)!.Value, 1e-6);
            // With nothing known of the residents it has nothing to compare against.
            Assert.True(felt.LeaveWorth(newcomer, null) == null);
            Assert.True(felt.LeaveWorth(new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 500 }, residents) == null);
        });
        test("a household compares a home with what it gets otherwise and with the world outside, whichever asks more", () =>
        {
            var seekers = new[]
            {
                new HomeSeeker { Income = 1000, CurrentScore = 20, CurrentCost = 200 },                  // happiness not known
                new HomeSeeker { Income = 1000, Happiness = 35, CurrentScore = 0, CurrentCost = 500 },   // content: staying asks more
                new HomeSeeker { Income = 1000, Happiness = 20, CurrentScore = 0, CurrentCost = 500 },   // unhappy: outside asks more
                new HomeSeeker { Income = 600 },                                                           // no home
            };
            var outcomes = HomeMarket.Settle(seekers, new List<HomeOption>(), (h, o) => 0);
            var residents = new ResidentAnchor { Happiness = 40, Worth = 300 };
            var references = HomeMarket.References(seekers, outcomes, felt, residents);
            Near(felt.Total(seekers[0], 20, 200), references[0]!.Value);
            Near(100, references[1]!.Value);
            Near(300, references[2]!.Value);
            Near(100, references[3]!.Value);
            Assert.True(HomeMarket.References(seekers, outcomes, felt, null)[3] == null);
        });
        test("fill price is the highest rent at which all proposed homes are taken", () =>
        {
            var seekers = new[] { S(300), S(200), S(100) };
            var options = new List<HomeOption> { new HomeOption { Units = 2, Rent = 0 } };
            var price = HomeMarket.FillPrice(seekers, options, 0, (h, o) => 1, plain, null, 1000);
            Near(199.99, price!.Value, 1e-6);
            Near(0, options[0].Rent); // restored
        });
        test("a proposal's fill price is what the last household needed to fill it would offer", () =>
        {
            // Both have homes scoring 0 that cost 200; the proposal scores 100 for one and 50 for the other.
            var seekers = new[] { new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 200 }, new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 200 } };
            var options = new List<HomeOption> { new HomeOption { Units = 2, Rent = 0, Bills = 20 } };
            var price = HomeMarket.FillPrice(seekers, options, 0, (h, o) => h == 0 ? 100 : 50, felt, null, 5000);
            Near(230, price!.Value, 1e-6);
            options[0].Units = 1;
            Near(280, HomeMarket.FillPrice(seekers, options, 0, (h, o) => h == 0 ? 100 : 50, felt, null, 5000)!.Value, 1e-6);
        });
        test("homes under construction compete for the same seekers", () =>
        {
            var seekers = new[] { S(300), S(200) };
            // option 0 is better and under construction; option 1 is the proposal
            var options = new List<HomeOption> { new HomeOption { Units = 1, Rent = 10 }, new HomeOption { Units = 1, Rent = 0 } };
            var price = HomeMarket.FillPrice(seekers, options, 1, (h, o) => o == 0 ? 10 : 5, plain, null, 1000);
            Near(199.99, price!.Value, 1e-6);
        });
        test("no fill price when too few seekers want the proposal", () =>
        {
            var options = new List<HomeOption> { new HomeOption { Units = 3 } };
            Assert.True(HomeMarket.FillPrice(new[] { S(100) }, options, 0, (h, o) => 1, plain, null, 1000) == null);
        });
        test("a supported household does not bid a rent up", () =>
        {
            var options = new List<HomeOption> { new HomeOption { Units = 1 } };
            Assert.True(HomeMarket.FillPrice(new[] { new HomeSeeker { NeedsSupport = true } }, options, 0, (h, o) => 1, plain, null, 400) == null);
        });

        test("outcomes keep the current home's score and cost when nothing better is free", () =>
        {
            var seekers = new[] { new HomeSeeker { Income = 100, CurrentScore = 7, CurrentCost = 30 }, S(100) };
            var options = new List<HomeOption> { new HomeOption { Units = 1, Rent = 10, Bills = 5 } };
            var outcomes = HomeMarket.Settle(seekers, options, (h, o) => 9);
            Near(9, outcomes[0].Score); Near(15, outcomes[0].Cost); Assert.Equal(0, outcomes[0].Option);
            Assert.True(!outcomes[1].Housed);
            var stays = HomeMarket.Settle(seekers, options, (h, o) => 9, 0);
            Near(7, stays[0].Score); Near(30, stays[0].Cost); Assert.Equal(-1, stays[0].Option);
        });
        test("each household bids on every home worth more to it at its rent now, not only the best", () =>
        {
            // Two full streets: a home scoring 100 at rent 300, and one scoring 60 at rent 100.
            var targets = new[] { new HomeTarget { Rent = 300 }, new HomeTarget { Rent = 100 } };
            double Score(int h, int t) => t == 0 ? 100 : 60;
            // A household with a home scoring 0 that costs 200, with 1,000 a day: the dearer home
            // is worth 400 to it, no more than its own, and the cheaper one 460, so it bids for that one only.
            var poorer = new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 200 };
            // One with 3,000 a day keeps the game's highest wellbeing at either rent, so both
            // homes are worth more to it, and it bids for both.
            var richer = new HomeSeeker { Income = 3000, CurrentScore = 0, CurrentCost = 200 };
            var seekers = new[] { poorer, richer };
            var outcomes = HomeMarket.Settle(seekers, new List<HomeOption>(), (h, o) => 0);
            var references = HomeMarket.References(seekers, outcomes, felt, null);
            var bids = HomeMarket.Bids(seekers, outcomes, references, targets, Score, felt, 5000);
            Assert.Equal(1, bids[0].Count); Assert.Equal(2, bids[1].Count);
            Near(2300, bids[0][0], 1e-6); // the richer household, as in the test above
            Near(2260, bids[1][0], 1e-6); // the richer: 60 more score is worth up to a spare 740
            Near(260, bids[1][1], 1e-6);  // the poorer: 60 more score is worth 60 more than the 200 it pays
        });
        test("a household that would stay bids only for a home worth more than staying by the stay bonus", () =>
        {
            var seekers = new[] { new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 200 } };
            var outcomes = HomeMarket.Settle(seekers, new List<HomeOption>(), (h, o) => 0);
            var reluctant = new HomeValuation { Wellbeing = spare => spare / 10 - 40, StayBonus = 50 };
            var references = HomeMarket.References(seekers, outcomes, reluctant, null);
            Near(450, references[0]!.Value);
            // A home scoring 40 more at the rent it pays now is not worth the move.
            Assert.Equal(0, HomeMarket.Bids(seekers, outcomes, references, new[] { new HomeTarget { Rent = 200 } }, (h, t) => 40, reluctant, 5000)[0].Count);
            // One scoring 100 more is, and the bid is 50 short of what it would be without the bonus.
            Near(250, HomeMarket.Bids(seekers, outcomes, references, new[] { new HomeTarget { Rent = 200 } }, (h, t) => 100, reluctant, 5000)[0][0], 1e-6);
            // A household with no home has nothing to stay in.
            var newcomer = new[] { new HomeSeeker { Income = 1000 } };
            var none = HomeMarket.Settle(newcomer, new List<HomeOption>(), (h, o) => 0);
            Assert.True(HomeMarket.References(newcomer, none, reluctant, null)[0] == null);
        });
        test("no household bids for a home whose rent now is above its bid, or one it cannot afford", () =>
        {
            var seekers = new[] { new HomeSeeker { Income = 1000, CurrentScore = 0, CurrentCost = 200 }, new HomeSeeker { Income = 150 } };
            var outcomes = HomeMarket.Settle(seekers, new List<HomeOption>(), (h, o) => 0);
            var references = HomeMarket.References(seekers, outcomes, felt, null);
            // Scoring 100 it is worth 300 a day to the first household; at 350 it does not bid. The second cannot pay 350.
            Assert.Equal(0, HomeMarket.Bids(seekers, outcomes, references, new[] { new HomeTarget { Rent = 350 } }, (h, t) => 100, felt, 5000)[0].Count);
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

        // Wellbeing from -40 with nothing to spare to +40 at 800 a person, held there,
        // with a little for every unit spare beyond, as the mod sets it.
        var market = new HomeValuation { Wellbeing = spare => spare / 10 - 40, StayBonus = 0, TieBreak = 1e-5 };
        HomeChooser Chooser(double income, int size, double[] scores, double[]? commutes = null, int current = -1, double? outside = null) => new HomeChooser
        {
            Seeker = new HomeSeeker { Income = income, Size = size },
            Places = Enumerable.Range(0, scores.Length).ToArray(),
            Scores = scores, Bills = new double[scores.Length], Commutes = commutes ?? new double[scores.Length],
            Current = current, Outside = outside,
        };
        test("of two homes otherwise equal the cheaper is chosen, even where wellbeing is at its limit", () =>
        {
            var rich = Chooser(100000, 1, new[] { 100.0, 100.0 });
            Assert.Equal(1, HomeAuction.Choose(market, rich, new[] { 1000.0, 999.0 }, out _, out _));
            Assert.Equal(0, HomeAuction.Choose(market, rich, new[] { 999.0, 1000.0 }, out _, out _));
            var modest = Chooser(1000, 2, new[] { 100.0, 100.0 });
            Assert.Equal(1, HomeAuction.Choose(market, modest, new[] { 300.0, 299.0 }, out _, out _));
        });
        test("getting to work counts as money, valued as job choice values it", () =>
        {
            // An hour each way at 10 an hour, half the pay counted, costs twice the time: 20.
            Near(20, HomeCommute.Trip(262144.0 / 1440, 10, 0.5), 1e-9);
            // Two homes scoring the same: 500 rent with no commute leaves more than 300 rent and a 300 commute.
            var worker = Chooser(2000, 1, new[] { 100.0, 100.0 }, new[] { 0.0, 300.0 });
            Assert.Equal(0, HomeAuction.Choose(market, worker, new[] { 500.0, 300.0 }, out _, out _));
            Assert.Equal(1, HomeAuction.Choose(market, worker, new[] { 500.0, 150.0 }, out _, out _));
        });
        test("the household that would pay most gets the best street, at what the next would pay", () =>
        {
            // A good street (score 100, one home) and a plain one (score 0, two homes).
            // Above the plain street, the good one is worth up to 300 to the richest (whose
            // wellbeing is held at its limit there), 200 to the couple, 100 to the poorest.
            var choosers = new[]
            {
                Chooser(1000, 1, new[] { 100.0, 0.0 }),
                Chooser(1200, 2, new[] { 100.0, 0.0 }),
                Chooser(400, 1, new[] { 100.0, 0.0 }),
            };
            var result = HomeAuction.Run(market, choosers, new[] { 0.0, 0.0 }, new[] { 1.0, 2.0 });
            Assert.True(result.Settled);
            Assert.Equal(1, result.OverAtStart);
            Assert.Equal(0, result.Choices[0]);
            Assert.Equal(1, result.Choices[1]);
            Assert.Equal(1, result.Choices[2]);
            Near(200, result.Rents[0], 0.1);
            Near(0, result.Rents[1]);
        });
        test("a household counts once, however many streets it would rather live on", () =>
        {
            var one = new[] { Chooser(5000, 1, new[] { 100.0, 90.0, 80.0 }) };
            var result = HomeAuction.Run(market, one, new[] { 10.0, 10.0, 10.0 }, new[] { 1.0, 1.0, 1.0 });
            Assert.True(result.Settled);
            Assert.Equal(0, result.OverAtStart);
            Assert.True(result.Rents.All(r => r == 10.0));
        });
        test("leaving the city limits what a household pays, and it leaves when outbid", () =>
        {
            // Worth 500 below a rent of 200, then 10 less for every 1 more rent.
            var a = Chooser(1000, 1, new[] { 100.0 }, outside: 300);   // would pay up to 400
            var b = Chooser(1000, 1, new[] { 100.0 }, outside: 450);   // up to 250
            var result = HomeAuction.Run(market, new[] { a, b }, new[] { 0.0 }, new[] { 1.0 });
            Assert.True(result.Settled);
            Near(250, result.Rents[0], 0.1);
            Assert.Equal(0, result.Choices[0]);
            Assert.Equal(-1, result.Choices[1]);
        });
        test("the home a household has counts its reluctance to move", () =>
        {
            var stays = new HomeValuation { Wellbeing = spare => spare / 10 - 40, StayBonus = 20, TieBreak = 1e-5 };
            var tenant = Chooser(1000, 1, new[] { 0.0, 15.0, 25.0 }, current: 0);
            Assert.Equal(0, HomeAuction.Choose(stays, tenant, new[] { 100.0, 100.0, 1000.0 }, out _, out _));
            Assert.Equal(2, HomeAuction.Choose(stays, tenant, new[] { 100.0, 100.0, 100.0 }, out _, out _));
            // Its own home is not given up for one it cannot afford.
            Assert.Equal(0, HomeAuction.Choose(stays, tenant, new[] { 100.0, 100.0, 1000.0 }, out _, out _));
        });
        test("a household keeps its best places and its own home, and chooses the same among them", () =>
        {
            var tenant = Chooser(1000, 1, new[] { 0.0, 50.0, 10.0, 40.0, 30.0 }, current: 0);
            var rents = new[] { 100.0, 100.0, 100.0, 100.0, 2000.0 };
            var kept = HomeAuction.Kept(market, tenant, rents, 2);
            Assert.Equal(3, kept.Places.Length);
            Assert.True(kept.Places.Contains(0) && kept.Places.Contains(1) && kept.Places.Contains(3));
            Assert.Equal(0, kept.Places[kept.Current]);
            Assert.Equal(tenant.Places[HomeAuction.Choose(market, tenant, rents, out _, out _)], kept.Places[HomeAuction.Choose(market, kept, rents, out _, out _)]);
        });
        test("the auction a round at a time ends where it does in one go", () =>
        {
            var choosers = new[]
            {
                Chooser(1000, 1, new[] { 100.0, 0.0 }),
                Chooser(1200, 2, new[] { 100.0, 0.0 }),
                Chooser(400, 1, new[] { 100.0, 0.0 }),
            };
            var whole = HomeAuction.Run(market, choosers, new[] { 0.0, 0.0 }, new[] { 1.0, 2.0 });
            var stepped = new HomeAuction.Market(market, choosers, new[] { 0.0, 0.0 }, new[] { 1.0, 2.0 });
            int rounds = 0;
            while (!stepped.Done && rounds++ < 100) stepped.Round();
            Assert.True(stepped.Result.Settled);
            Near(whole.Rents[0], stepped.Result.Rents[0], 1e-9);
            Assert.Equal(whole.Rounds, stepped.Result.Rounds);
        });
    }
}
