using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Diagnostic: predictions against results. It never changes the game.
    //
    // Businesses. Every simulation frame it reads each company's money and adds up what
    // came in and what went out. Four times a game day it sets that beside the day the
    // quote's rules give for the same company in the state it is in: revenue against
    // money received, inputs against the game's own count of money spent buying, and
    // wages, rent, upkeep, fees and tax against the rest of the money that went out
    // (the daily payout to workers is recognised and set aside). Companies the mod
    // placed are also compared with the quote they were placed on.
    //
    // Homes and premises. Buildings the construction gate judged are followed to see
    // whether they filled, and at what rent. The move-in projection's pick of which
    // free homes get taken is compared with where households then moved in.
    //
    // Reading money every frame costs frame time, so this is for testing.
    public partial class PredictionCheckSystem : GameSystemBase
    {
        private sealed class Track
        {
            public int Money, BuyCounter;
            public uint Since;
            public double In, Out, Bought, Dividends;
            // Stock held when tracking began, valued at producer prices.
            public double InputStock, OutputStock;
        }

        private sealed class Placed
        {
            public Entity Company, Site;
            public BusinessBook.Explained Quote;
            public string By = "";
            public Resource Output;
            public bool Commercial;
            public uint Frame;
        }

        private sealed class Judged
        {
            public float3 Position;
            public Entity Prefab, Building;
            public string Kind = "";
            public int Units;
            public double FillPrice, FloorRent;
            public bool Build, Applied;
            public uint Frame;
        }

        private struct HomeForecast { public Entity Building; public int Free, Households, Taken; }

        private sealed class Group
        {
            public int Count, Staff, Jobs;
            public double Days, Efficiency, PriceFactor;
            public readonly Comparison Revenue = new Comparison(), Inputs = new Comparison(), Other = new Comparison(), Net = new Comparison();
            // Revenue and inputs with the change in stock counted: what was made or
            // used, whenever the money for it moves.
            public readonly Comparison Made = new Comparison(), Used = new Comparison();
            public double Wages, Rent, Upkeep, Fees, Tax, TaxGame, Dividends, GamePurchases;
            public int Watched;
            public double Passing;
            public readonly List<string> Examples = new List<string>();
        }

        private const uint ReportEvery = GameReads.FramesPerDay / 4;
        private const int MostCompanies = 800, MostJudged = 400;

        private EntityQuery companies, buildings, households;
        private HouseholdCosts costs = null!;
        private SalesMeterSystem sales = null!;
        private TaxSystem taxes = null!;
        // Each household's money and goods at the last census, to see how fast it piles up.
        private readonly Dictionary<Entity, int> wealthBefore = new Dictionary<Entity, int>();
        private uint censusFrame;
        private bool settingsLogged;
        private SimulationSystem simulation = null!;
        private BusinessSiteMarket market = null!;
        private HousingProjection housing = null!;
        private ResourceSystem resourceSystem = null!;
        private readonly Dictionary<Entity, Track> tracks = new Dictionary<Entity, Track>();
        private readonly List<Placed> placed = new List<Placed>();
        private readonly List<Judged> judged = new List<Judged>();
        private List<HomeForecast>? forecast;
        private uint forecastFrame, lastReport = uint.MaxValue;
        private bool stopped;

        private static bool On => Mod.Settings?.PredictionCheck == DiagnosticMode.Observe;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 1;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            market = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
            housing = World.GetOrCreateSystemManaged<HousingProjection>();
            resourceSystem = World.GetOrCreateSystemManaged<ResourceSystem>();
            costs = World.GetOrCreateSystemManaged<HouseholdCosts>();
            sales = World.GetOrCreateSystemManaged<SalesMeterSystem>();
            taxes = World.GetOrCreateSystemManaged<TaxSystem>();
            households = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<HouseholdCitizen>(), ComponentType.ReadOnly<Game.Economy.Resources>() },
                None = new[] { ComponentType.ReadOnly<TouristHousehold>(), ComponentType.ReadOnly<CommuterHousehold>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            companies = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<Game.Economy.Resources>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Game.Companies.StorageCompany>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            buildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>() },
                Any = new[] { ComponentType.ReadOnly<ResidentialProperty>(), ComponentType.ReadOnly<CommercialProperty>(), ComponentType.ReadOnly<IndustrialProperty>(), ComponentType.ReadOnly<OfficeProperty>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            tracks.Clear(); placed.Clear(); judged.Clear(); forecast = null; lastReport = uint.MaxValue;
            wealthBefore.Clear();
            settingsLogged = false;
        }

        // A company the mod placed, with the quote it was placed on.
        internal void NotePlacement(Entity company, Entity site, BusinessBook.Explained quote, Resource output, bool commercial, string by)
        {
            if (!On || placed.Count >= MostJudged) return;
            placed.Add(new Placed { Company = company, Site = site, Quote = quote, Output = output, Commercial = commercial, By = by, Frame = simulation.frameIndex });
        }

        // A proposed building the construction gate judged by fill price.
        internal void NoteJudgement(ProposalEvaluator.Judgement j, bool applied)
        {
            if (!On || j.Repeat || !j.FillPrice.HasValue && j.Build || judged.Count >= MostJudged) return;
            if (applied && !j.Build) return; // never built, so there is nothing to follow
            judged.Add(new Judged
            {
                Position = j.Position, Prefab = j.Prefab, Kind = j.Kind, Units = j.Units, FillPrice = j.FillPrice ?? 0, FloorRent = j.FloorRent,
                Build = j.Build, Applied = applied, Frame = simulation.frameIndex,
            });
        }

        protected override void OnUpdate()
        {
            if (stopped || !On) return;
            try
            {
                Sample();
                uint frame = simulation.frameIndex;
                if (lastReport == uint.MaxValue) { lastReport = frame; Households(frame); return; }
                if (unchecked(frame - lastReport) < ReportEvery) return;
                lastReport = frame;
                Report(frame);
            }
            catch (Exception error)
            {
                stopped = true;
                Mod.Log.Error(error, "prediction check stopped for this session; nothing else is affected");
            }
        }

        // Reads every company's money and adds the change since the last frame to what
        // came in or what went out.
        private void Sample()
        {
            var em = EntityManager;
            em.CompleteDependencyBeforeRO<Game.Economy.Resources>();
            em.CompleteDependencyBeforeRO<CompanyStatisticData>();
            uint frame = simulation.frameIndex;
            using var entities = companies.ToEntityArray(Allocator.Temp);
            foreach (var company in entities)
            {
                int money = EconomyUtils.GetResources(Resource.Money, em.GetBuffer<Game.Economy.Resources>(company, true));
                int counter = em.HasComponent<CompanyStatisticData>(company) ? em.GetComponentData<CompanyStatisticData>(company).m_CurrentCostOfBuyingResources : 0;
                if (!tracks.TryGetValue(company, out var t))
                {
                    if (tracks.Count < MostCompanies)
                    {
                        var (inputs, outputs) = StockOf(company);
                        tracks[company] = new Track { Money = money, BuyCounter = counter, Since = frame, InputStock = inputs, OutputStock = outputs };
                    }
                    continue;
                }
                int delta = money - t.Money;
                // The game's purchase counter starts again from zero once a day.
                int bought = counter >= t.BuyCounter ? counter - t.BuyCounter : counter;
                if (delta > 0) t.In += delta;
                else if (delta < 0)
                {
                    t.Out -= delta;
                    // Once a day the game pays an eighth of a company's cash to its workers.
                    if (bought == 0 && t.Money > 0 && -delta * 20L > t.Money && em.HasBuffer<Employee>(company))
                    {
                        int staff = em.GetBuffer<Employee>(company, true).Length;
                        if (staff > 0)
                        {
                            int payout = t.Money / (8 * staff) * staff;
                            if (payout > 0 && Math.Abs(-delta - payout) <= Math.Max(4, payout * 0.04)) t.Dividends -= delta;
                        }
                    }
                }
                t.Bought += bought;
                t.Money = money; t.BuyCounter = counter;
            }
            if (tracks.Count > 0 && (frame & 4095) == 0)
                foreach (var gone in tracks.Keys.Where(c => !em.Exists(c)).ToList()) tracks.Remove(gone);
        }

        // A company's stock of what it uses and, if it is not a shop, of what it makes:
        // held, plus goods bought and on their way in, plus goods sent out and not yet
        // paid for. A shop's product counts as what it uses.
        private (double inputs, double outputs) StockOf(Entity company)
        {
            var em = EntityManager;
            var prefab = em.GetComponentData<PrefabRef>(company).m_Prefab;
            if (!em.HasComponent<IndustrialProcessData>(prefab)) return (0, 0);
            var process = em.GetComponentData<IndustrialProcessData>(prefab);
            bool shop = em.HasComponent<ServiceAvailable>(company);
            var held = em.GetBuffer<Game.Economy.Resources>(company, true);
            double In(Resource r)
            {
                if (r == Resource.NoResource) return 0;
                double units = EconomyUtils.GetResources(r, held);
                if (em.HasBuffer<CurrentTrading>(company))
                    foreach (var t in em.GetBuffer<CurrentTrading>(company, true))
                        if (t.m_TradingResource == r && t.m_TradingResourceAmount > 0) units += t.m_TradingResourceAmount;
                return units * market.Book.Price(r);
            }
            var in1 = process.m_Input1.m_Resource;
            var in2 = process.m_Input2.m_Resource;
            var made = process.m_Output.m_Resource;
            double inputs = In(in1) + (in2 == in1 ? 0 : In(in2));
            if (shop || made == Resource.NoResource || made == in1 || made == in2) return (inputs, 0);
            double output = EconomyUtils.GetResources(made, held);
            if (em.HasBuffer<CurrentTrading>(company))
                foreach (var t in em.GetBuffer<CurrentTrading>(company, true))
                    if (t.m_TradingResource == made && t.m_TradingResourceAmount < 0) output -= t.m_TradingResourceAmount;
            return (inputs, output * market.Book.Price(made));
        }

        private static string Share(Comparison c) => double.IsNaN(c.Ratio) ? "n/a" : c.Ratio.ToString("P0");

        private void Report(uint frame)
        {
            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            market.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
            var book = market.Book;
            if (book.LedgerReady) { Businesses(frame, book); Placements(frame, book); }
            Buildings(frame, economy);
            Homes(frame, economy);
            Households(frame);
        }

        // Where residents' money comes from and goes, per day, and how much piles up.
        private void Households(uint frame)
        {
            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            costs.Refresh(frame);
            var workers = GetComponentLookup<Worker>(true);
            var citizens = GetComponentLookup<Citizen>(true);
            var health = GetComponentLookup<HealthProblem>(true);
            var rates = taxes.GetTaxRates();
            if (!settingsLogged)
            {
                settingsLogged = true;
                var m = economy.m_ResourceConsumptionMultiplier;
                double perUpdate = economy.m_ResourceConsumptionPerCitizen;
                int updates = HouseholdBehaviorSystem.kUpdatesPerDay;
                Mod.Log.Info($"prediction-check game settings: wages a day by job level {economy.m_Wage0}, {economy.m_Wage1}, {economy.m_Wage2}, {economy.m_Wage3}, {economy.m_Wage4}; " +
                             $"commuters paid {economy.m_CommuterWageMultiplier:F2} of that; pension {economy.m_Pension}, unemployment benefit {economy.m_UnemploymentBenefit}, family allowance {economy.m_FamilyAllowance}; " +
                             $"goods used per person per day: {updates} times {perUpdate:F2} times a factor from {m.x:F2} to {m.x + m.y:F2} that rises with wealth, " +
                             $"so from {updates * perUpdate * HouseholdBehaviorSystem.GetConsumptionMultiplier(m, 0):F0} with nothing held to {updates * perUpdate * (m.x + m.y):F0} at 5000 held; " +
                             $"tourists use {economy.m_TouristConsumptionMultiplier:F2} of that");
            }
            double income = 0, companyPay = 0, cityPay = 0, outsidePay = 0, rent = 0, bills = 0, used = 0, stock = 0, held = 0, change = 0, wellbeing = 0;
            var happinessQuery = GetEntityQuery(ComponentType.ReadOnly<CitizenHappinessParameterData>());
            bool curve = !happinessQuery.IsEmptyIgnoreFilter;
            var happiness = curve ? happinessQuery.GetSingleton<CitizenHappinessParameterData>() : default;
            int count = 0, residents = 0, rich = 0, followed = 0, workersIn = 0;
            var wealths = new List<int>();
            var now = new Dictionary<Entity, int>();
            var billsByBuilding = new Dictionary<Entity, double>();
            double days = censusFrame == 0 ? 0 : unchecked(frame - censusFrame) / (double)GameReads.FramesPerDay;
            using (var all = households.ToEntityArray(Allocator.Temp))
                foreach (var household in all)
                {
                    var members = em.GetBuffer<HouseholdCitizen>(household, true);
                    var renter = em.GetComponentData<PropertyRenter>(household);
                    count++; residents += members.Length;
                    int earns = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates);
                    income += earns;
                    double owes = renter.m_Rent;
                    for (int i = 0; i < members.Length; i++)
                    {
                        var citizen = members[i].m_Citizen;
                        if (!em.HasComponent<Worker>(citizen)) continue;
                        var job = em.GetComponentData<Worker>(citizen);
                        int wage = economy.GetWage(job.m_Level);
                        workersIn++;
                        if (em.HasComponent<CompanyData>(job.m_Workplace)) companyPay += wage;
                        else if (em.HasComponent<Game.Objects.OutsideConnection>(job.m_Workplace)) outsidePay += wage;
                        else cityPay += wage;
                    }
                    rent += renter.m_Rent;
                    var home = renter.m_Property;
                    if (home != Entity.Null && em.HasComponent<PrefabRef>(home))
                    {
                        if (!billsByBuilding.TryGetValue(home, out double b))
                            billsByBuilding[home] = b = costs.HomeBills(home, em.GetComponentData<PrefabRef>(home).m_Prefab, economy);
                        bills += b; owes += b;
                    }
                    // The game's own count of what the household uses in a day, in the money its goods cost.
                    var data = em.GetComponentData<Household>(household);
                    used += data.m_ConsumptionPerDay; stock += data.m_Resources;
                    double spare = Math.Max(0, earns - owes) / Math.Max(1, members.Length);
                    if (curve && earns > 0) wellbeing += Math.Min(40, Math.Max(-40, CitizenHappinessSystem.GetConsumptionHappiness((float)spare, in happiness)));
                    int wealth = EconomyUtils.GetHouseholdTotalWealth(em.GetComponentData<Household>(household), em.GetBuffer<Game.Economy.Resources>(household, true));
                    held += wealth; wealths.Add(wealth); now[household] = wealth;
                    if (wealth >= 5000) rich++;
                    if (wealthBefore.TryGetValue(household, out int before) && days > 0) { change += (wealth - before) / days; followed++; }
                }
            wealthBefore.Clear();
            foreach (var kv in now) wealthBefore[kv.Key] = kv.Value;
            censusFrame = frame;
            if (count == 0) return;
            wealths.Sort();
            double allowances = Math.Max(0, income - companyPay - cityPay - outsidePay);
            Mod.Log.Info($"prediction-check households: {count} households, {residents} residents, {workersIn} in work; per day: income after tax {income:F0} " +
                         $"(wages before tax from company jobs {companyPay:F0}, city jobs {cityPay:F0}, jobs outside {outsidePay:F0}); " +
                         $"rent {rent:F0}, home bills {bills:F0}; income left after those {income - rent - bills:F0}, {(residents > 0 ? (income - rent - bills) / residents : 0):F0} a resident; " +
                         $"goods used by the game's own count {used:F0} (stock of goods held {stock:F0}), shops took {sales.CityTakingsPerDay():F0}; " +
                         $"average wellbeing from spare income {(count > 0 ? wellbeing / count : 0):+0.0;-0.0;0.0} on the game's scale of -40 to 40; " +
                         $"money and goods held {held:F0} in all, middle household {wealths[wealths.Count / 2]}, " +
                         $"{rich} of {count} at or above 5000, where the game stops raising consumption with wealth" +
                         (followed > 0 ? $"; held changed by {change:F0} a day across {followed} households followed {days:F2} days" : ""));
        }

        private string KindOf(BusinessBook.CompanyRecord r)
        {
            if (r.Commercial) return "shops";
            if (EntityManager.HasComponent<Game.Companies.ExtractorCompany>(r.Entity)) return "extractors";
            return EconomyUtils.GetWeight(EntityManager, r.Output, resourceSystem.GetPrefabs()) == 0f ? "offices" : "industry";
        }

        private void Businesses(uint frame, BusinessBook book)
        {
            var groups = new Dictionary<string, Group>();
            foreach (var r in book.Records)
            {
                if (!r.HasLedger || !tracks.TryGetValue(r.Entity, out var t)) continue;
                uint age = unchecked(frame - t.Since);
                if (age < ReportEvery) continue;
                double perDay = GameReads.FramesPerDay / (double)age;
                string kind = KindOf(r);
                if (!groups.TryGetValue(kind, out var g)) groups[kind] = g = new Group();
                var q = r.Ledger;
                double other = q.Wages + q.Rent + q.Upkeep + q.Fees + q.Tax;
                double otherOut = (t.Out - t.Bought - t.Dividends) * perDay;
                g.Count++; g.Staff += r.Workers; g.Jobs += r.MaxWorkers; g.Days += age / (double)GameReads.FramesPerDay;
                g.Efficiency += r.Efficiency; g.PriceFactor += r.Basis.PriceFactor; g.Passing += r.Basis.PassingShare;
                g.Revenue.Add(q.Revenue, t.In * perDay);
                g.Inputs.Add(q.InputCost, t.Bought * perDay);
                g.Other.Add(other, otherOut);
                var (inputStock, outputStock) = StockOf(r.Entity);
                double made = (t.In + outputStock - t.OutputStock) * perDay;
                double used = (t.Bought - (inputStock - t.InputStock)) * perDay;
                g.Made.Add(q.Revenue, made);
                g.Used.Add(q.InputCost, used);
                g.Net.Add(q.Margin, made - used - otherOut);
                if (r.MeasuredUnits.HasValue) g.Watched++;
                g.Wages += q.Wages; g.Rent += q.Rent; g.Upkeep += q.Upkeep; g.Fees += q.Fees;
                g.Tax += q.Tax; g.TaxGame += r.TaxPaid; g.Dividends += t.Dividends * perDay; g.GamePurchases += r.Purchases;
                if (g.Examples.Count < 2)
                    g.Examples.Add($"{r.Output} company={GameReads.Id(r.Entity)}, {r.Workers} staff of {r.MaxWorkers} jobs, efficiency {r.Efficiency:F2}" +
                                   (r.Commercial ? $", price factor {r.Basis.PriceFactor:F2}, own stocking add-on {r.Basis.OwnAddOn:F1} a unit" : "") +
                                   $", {r.Basis.Units:F0} units a day: revenue predicted {q.Revenue:F0}, received {t.In * perDay:F0}; inputs predicted {q.InputCost:F0} " +
                                   $"({r.Basis.InputPerUnit:F1} + {r.Basis.InputAddOnPerUnit:F1} a unit), paid {t.Bought * perDay:F0}; " +
                                   $"wages {q.Wages:F0}, rent {q.Rent:F0}, upkeep {q.Upkeep:F0}, fees {q.Fees:F0}, tax {q.Tax:F0} together {other:F0}, other money out {otherOut:F0}; " +
                                   $"payout to workers {t.Dividends * perDay:F0}; with stock counted: revenue {made:F0}, inputs {used:F0}, left predicted {q.Margin:F0}, measured {made - used - otherOut:F0}");
            }
            if (groups.Count == 0) { Mod.Log.Info("prediction-check businesses: none tracked for a quarter day yet"); return; }
            foreach (var kv in groups.OrderBy(k => k.Key))
            {
                var g = kv.Value;
                Mod.Log.Info($"prediction-check {kv.Key}: {g.Count} companies followed {g.Days / g.Count:F2} days on average, {g.Staff} staff in {g.Jobs} jobs, " +
                             $"building efficiency {g.Efficiency / g.Count:F2}" + (kv.Key == "shops" ? $", price factor {g.PriceFactor / g.Count:F2}, sales measured at {g.Watched}, share sold in passing at the producer price {g.Passing / g.Count:P0}" : "") + "; per day: " +
                             $"revenue predicted {g.Revenue.Predicted:F0}, money in {g.Revenue.Actual:F0} ({Share(g.Revenue)}), with stock made counted {g.Made.Actual:F0} ({Share(g.Made)}); " +
                             $"inputs predicted {g.Inputs.Predicted:F0}, money spent buying {g.Inputs.Actual:F0} ({Share(g.Inputs)}), with stock used counted {g.Used.Actual:F0} ({Share(g.Used)}); the game's count for yesterday {g.GamePurchases:F0}; " +
                             $"wages {g.Wages:F0} + rent {g.Rent:F0} + upkeep {g.Upkeep:F0} + fees {g.Fees:F0} + tax {g.Tax:F0} (the game's figure {g.TaxGame:F0}) " +
                             $"predicted {g.Other.Predicted:F0}, other money out {g.Other.Actual:F0} ({Share(g.Other)}); payout to workers {g.Dividends:F0}; " +
                             $"left after everything predicted {g.Net.Predicted:F0}, measured {g.Net.Actual:F0}");
                foreach (var line in g.Examples) Mod.Log.Info("  " + line);
            }
        }

        // Companies the mod placed: the quote they were placed on against how they did.
        private void Placements(uint frame, BusinessBook book)
        {
            if (placed.Count == 0) return;
            var em = EntityManager;
            var byEntity = new Dictionary<Entity, BusinessBook.CompanyRecord>();
            foreach (var r in book.Records) byEntity[r.Entity] = r;
            var revenue = new Comparison(); var net = new Comparison(); var staff = new Comparison(); var costs = new Comparison();
            var units = new Comparison();
            int there = 0, gone = 0, elsewhere = 0, young = 0, lines = 0;
            foreach (var p in placed)
            {
                if (!em.Exists(p.Company)) { gone++; continue; }
                var home = em.HasComponent<PropertyRenter>(p.Company) ? em.GetComponentData<PropertyRenter>(p.Company).m_Property : Entity.Null;
                if (home != p.Site) { elsewhere++; continue; }
                there++;
                if (!tracks.TryGetValue(p.Company, out var t) || !byEntity.TryGetValue(p.Company, out var r)) { young++; continue; }
                uint age = unchecked(frame - t.Since);
                if (age < ReportEvery) { young++; continue; }
                double perDay = GameReads.FramesPerDay / (double)age;
                var q = p.Quote.Quote;
                double predictedCosts = q.InputCost + q.Wages + q.Rent + q.Upkeep + q.Fees + q.Tax;
                var (inputStock, outputStock) = StockOf(p.Company);
                double made = (t.In + outputStock - t.OutputStock) * perDay;
                double used = (t.Bought - (inputStock - t.InputStock)) * perDay;
                double measuredCosts = used + (t.Out - t.Bought - t.Dividends) * perDay;
                revenue.Add(q.Revenue, made);
                if (p.Quote.Basis.HasValue && r.MeasuredUnits.HasValue) units.Add(p.Quote.Basis.Value.Units, r.MeasuredUnits.Value);
                costs.Add(predictedCosts, measuredCosts);
                net.Add(q.Margin, made - measuredCosts);
                if (p.Quote.Staff != null) staff.Add(p.Quote.Staff.Filled.Total, r.Workers);
                int fromOutside = 0;
                if (em.HasBuffer<Employee>(p.Company))
                    foreach (var employee in em.GetBuffer<Employee>(p.Company, true))
                        if (em.HasComponent<HouseholdMember>(employee.m_Worker) &&
                            em.HasComponent<CommuterHousehold>(em.GetComponentData<HouseholdMember>(employee.m_Worker).m_Household)) fromOutside++;
                if (lines++ < 12)
                    Mod.Log.Info($"  placed by {p.By}: {(p.Commercial ? "shop" : "company")} {p.Output} company={GameReads.Id(p.Company)}, {age / (double)GameReads.FramesPerDay:F2} days in: " +
                                 (p.Quote.Staff != null ? $"staff predicted {p.Quote.Staff.Filled.Total:F1} of {p.Quote.Staff.Jobs} jobs ({p.Quote.Staff.Filled.CommuterTotal:F1} commuters), now {r.Workers} of {r.MaxWorkers} ({fromOutside} commuters); " : $"staff now {r.Workers} of {r.MaxWorkers}; ") +
                                 $"revenue predicted {q.Revenue:F0}, measured {made:F0}; costs predicted {predictedCosts:F0} " +
                                 $"(inputs {q.InputCost:F0}, wages {q.Wages:F0}, rent {q.Rent:F0}, upkeep {q.Upkeep:F0}, fees {q.Fees:F0}, tax {q.Tax:F0}), measured {measuredCosts:F0}; " +
                                 $"left predicted {q.Margin:F0}, measured {made - measuredCosts:F0}; by its state now the rules give {(r.HasLedger ? r.Ledger.Margin.ToString("F0") : "n/a")}" +
                                 (p.Quote.Basis.HasValue && r.MeasuredUnits.HasValue ? $"; units sold predicted {p.Quote.Basis.Value.Units:F0}, seen {r.MeasuredUnits.Value:F0}" : ""));
            }
            Mod.Log.Info($"prediction-check placements: {placed.Count} placed by the mod; {there} still at their site, {elsewhere} not there, {gone} gone, {young} followed under a quarter day; " +
                         $"of {revenue.Count} followed longer, per day with stock counted: revenue predicted {revenue.Predicted:F0}, measured {revenue.Actual:F0} ({Share(revenue)}); " +
                         $"costs predicted {costs.Predicted:F0}, measured {costs.Actual:F0} ({Share(costs)}); left predicted {net.Predicted:F0}, measured {net.Actual:F0}; " +
                         $"shop units predicted {units.Predicted:F0}, seen {units.Actual:F0} ({Share(units)}); " +
                         $"staff predicted {staff.Predicted:F0}, now {staff.Actual:F0} ({Share(staff)})");
        }

        private static int HouseholdsIn(EntityManager em, Entity building)
        {
            int n = 0;
            if (em.HasBuffer<Renter>(building))
                foreach (var r in em.GetBuffer<Renter>(building, true))
                    if (em.HasComponent<Household>(r.m_Renter)) n++;
            return n;
        }

        // Buildings the construction gate judged: did they fill, and at what rent.
        private void Buildings(uint frame, EconomyParameterData economy)
        {
            if (judged.Count == 0) return;
            var em = EntityManager;
            using var entities = buildings.ToEntityArray(Allocator.Temp);
            using var transforms = buildings.ToComponentDataArray<Transform>(Allocator.Temp);
            foreach (var j in judged)
            {
                if (j.Building != Entity.Null && em.Exists(j.Building)) continue;
                j.Building = Entity.Null;
                for (int i = 0; i < entities.Length; i++)
                    if (math.distancesq(transforms[i].m_Position.xz, j.Position.xz) < 9f) { j.Building = entities[i]; break; }
            }
            foreach (bool homes in new[] { true, false })
            {
                foreach (bool verdict in new[] { true, false })
                {
                    var set = judged.Where(j => j.Kind.StartsWith("residential") == homes && j.Build == verdict).ToList();
                    if (set.Count == 0) continue;
                    int standing = 0, building = 0, missing = 0, full = 0, units = 0, taken = 0, rentCovered = 0, lines = 0;
                    double fill = 0, rent = 0, oldDays = 0;
                    var detail = new List<string>();
                    foreach (var j in set)
                    {
                        if (j.Building == Entity.Null) { missing++; continue; }
                        if (em.HasComponent<UnderConstruction>(j.Building)) { building++; continue; }
                        standing++;
                        var data = em.GetComponentData<Building>(j.Building);
                        var prefab = em.GetComponentData<PrefabRef>(j.Building).m_Prefab;
                        double asking = GameReads.RentPerUnit(em, prefab, GameReads.LandValueOf(em, data.m_RoadEdge), economy);
                        int has, of;
                        if (homes)
                        {
                            of = em.HasComponent<BuildingPropertyData>(prefab) ? em.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential) : j.Units;
                            has = HouseholdsIn(em, j.Building);
                        }
                        else
                        {
                            of = 1; has = 0;
                            if (em.HasBuffer<Renter>(j.Building))
                                foreach (var r in em.GetBuffer<Renter>(j.Building, true))
                                    if (em.HasComponent<CompanyData>(r.m_Renter)) has = 1;
                        }
                        units += of; taken += has; if (has >= of) full++;
                        fill += j.FillPrice; rent += asking; if (j.FillPrice >= asking) rentCovered++;
                        double days = unchecked(frame - j.Frame) / (double)GameReads.FramesPerDay;
                        oldDays += days;
                        if (lines++ < 6)
                            detail.Add($"{j.Kind} at ({j.Position.x:F0}, {j.Position.z:F0}), judged {days:F2} days ago: fill price {j.FillPrice:F0} against floor rent {j.FloorRent:F0}; " +
                                       $"asking rent now {asking:F0}; {has} of {of} {(homes ? "homes" : "premises")} taken");
                    }
                    string what = homes ? "homes" : "premises";
                    Mod.Log.Info($"prediction-check {(homes ? "home" : "business")} buildings the gate {(set[0].Applied ? "" : "would have ")}{(verdict ? "let through" : "turned down")}: {set.Count} judged; " +
                                 $"{standing} standing, {building} still being built, {missing} not built; of those standing, {full} full, {taken} of {units} {what} taken, " +
                                 $"judged {(standing > 0 ? oldDays / standing : 0):F2} days ago on average; average fill price {(standing > 0 ? fill / standing : 0):F0} against asking rent now {(standing > 0 ? rent / standing : 0):F0}; " +
                                 $"fill price covers the asking rent at {rentCovered} of {standing}");
                    foreach (var line in detail) Mod.Log.Info("  " + line);
                }
            }
        }

        // The move-in projection's pick of which free homes get taken, against where
        // households then moved in.
        // For reading only: the rent at which each occupied building would fill if its
        // homes were let afresh to the households living there and the recent seekers,
        // each offering by the same valuation; which is how a proposed building is
        // judged. Worked out twice: with a household that has no other home comparing
        // against the typical home at the typical cost (as the mod does now), and
        // against the typical home at the spare income where the game's wellbeing from
        // it is neither good nor bad, which does not move when rents do.
        private void FillRents(HousingProjection.View view, EconomyParameterData economy)
        {
            if (!view.Typical.HasValue) return;
            var em = EntityManager;
            var typical = view.Typical.Value;
            view.Outcomes ??= HomeMarket.Settle(view.Seekers, view.Options, view.Score);
            view.References ??= HomeMarket.References(view.Seekers, view.Outcomes, view.Valuation, view.Typical);
            var workers = GetComponentLookup<Worker>(true);
            var citizens = GetComponentLookup<Citizen>(true);
            var health = GetComponentLookup<HealthProblem>(true);
            var students = GetComponentLookup<Game.Citizens.Student>(true);
            var rates = taxes.GetTaxRates();
            var rents = new List<double>(); var going = new List<double>(); var neutral = new List<double>();
            var sitting = new List<double>(); var sittingNeutral = new List<double>();
            int looked = 0, goingAbove = 0, neutralAbove = 0, goingNone = 0, neutralNone = 0;
            using (var all = households.ToEntityArray(Allocator.Temp))
            {
                var seen = new HashSet<Entity>();
                foreach (var household in all)
                {
                    if (looked >= 60) break;
                    var home = em.GetComponentData<PropertyRenter>(household).m_Property;
                    if (home == Entity.Null || !em.HasComponent<ResidentialProperty>(home) || !em.HasComponent<Building>(home) || !em.HasBuffer<Renter>(home) || !seen.Add(home)) continue;
                    var prefab = em.GetComponentData<PrefabRef>(home).m_Prefab;
                    if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                    int homes = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential);
                    if (homes <= 0) continue;
                    looked++;
                    var quality = housing.QualityOf(home);
                    double bills = costs.HomeBills(home, prefab, economy);
                    var a = new List<double>(); var b = new List<double>();
                    double rent = 0;
                    foreach (var r in em.GetBuffer<Renter>(home, true))
                    {
                        if (!em.HasComponent<Household>(r.m_Renter) || !em.HasBuffer<HouseholdCitizen>(r.m_Renter)) continue;
                        var members = em.GetBuffer<HouseholdCitizen>(r.m_Renter, true);
                        if (members.Length == 0) continue;
                        if (em.HasComponent<PropertyRenter>(r.m_Renter)) rent = em.GetComponentData<PropertyRenter>(r.m_Renter).m_Rent;
                        // A supported household keeps its home whatever the rent.
                        if (CitizenUtils.IsHouseholdNeedSupport(members, ref citizens, ref students)) { homes--; continue; }
                        int children = 0, happy = 0;
                        for (int m = 0; m < members.Length; m++)
                        {
                            if (!citizens.HasComponent(members[m].m_Citizen)) continue;
                            var c = citizens[members[m].m_Citizen];
                            happy += c.Happiness;
                            if (c.GetAge() == CitizenAge.Child) children++;
                        }
                        var tenant = new HomeSeeker { Income = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates), Size = members.Length };
                        double score = HomeScoreAdapter.Score(quality, members.Length, children, happy / members.Length);
                        double most = Math.Max(1, tenant.Income);
                        double x = view.Valuation.Bid(tenant, score, bills, view.Valuation.Total(tenant, typical.Score, typical.Cost), most) ?? 0;
                        double y = view.Valuation.Bid(tenant, score, bills, typical.Score, most) ?? 0;
                        a.Add(x); b.Add(y); sitting.Add(x); sittingNeutral.Add(y);
                    }
                    for (int h = 0; h < view.Seekers.Count; h++)
                    {
                        var s = view.Households[h];
                        double score = HomeScoreAdapter.Score(quality, s.Size, s.Children, s.Happiness);
                        if (!(score > view.Outcomes[h].Score)) continue;
                        double most = Math.Max(1, view.Seekers[h].Income);
                        a.Add(view.Valuation.Bid(view.Seekers[h], score, bills, view.References[h], most) ?? 0);
                        b.Add(view.Valuation.Bid(view.Seekers[h], score, bills, view.Outcomes[h].Housed ? view.References[h] : typical.Score, most) ?? 0);
                    }
                    a.Sort((p, q) => q.CompareTo(p)); b.Sort((p, q) => q.CompareTo(p));
                    // The highest rent at which all its homes are taken: the offer of the last household needed.
                    double fillA = homes >= 1 && a.Count >= homes ? a[homes - 1] : 0, fillB = homes >= 1 && b.Count >= homes ? b[homes - 1] : 0;
                    rents.Add(rent); going.Add(fillA); neutral.Add(fillB);
                    if (fillA > rent) goingAbove++; if (fillB > rent) neutralAbove++;
                    if (!(fillA > 0)) goingNone++; if (!(fillB > 0)) neutralNone++;
                }
            }
            if (looked == 0) return;
            static double Mid(List<double> v) { v.Sort(); return v.Count > 0 ? v[v.Count / 2] : 0; }
            static double At(List<double> v, double share) { v.Sort(); return v.Count > 0 ? v[Math.Min(v.Count - 1, (int)(v.Count * share))] : 0; }
            Mod.Log.Info($"prediction-check fill rents (for reading only): {looked} occupied buildings let afresh to their tenants and the recent seekers; rent paid, middle building {Mid(rents):F0}; " +
                         $"comparing against the going rate: fills at {Mid(going):F0} in the middle building (a quarter below {At(going, 0.25):F0}, a quarter above {At(going, 0.75):F0}), above the rent paid in {goingAbove}, would not fill at any rent in {goingNone}; " +
                         $"comparing against neutral wellbeing: fills at {Mid(neutral):F0} (a quarter below {At(neutral, 0.25):F0}, a quarter above {At(neutral, 0.75):F0}), above the rent paid in {neutralAbove}, would not fill at any rent in {neutralNone}; " +
                         $"what the {sitting.Count} sitting tenants would offer for their own homes: against the going rate middle {Mid(sitting):F0}, against neutral wellbeing middle {Mid(sittingNeutral):F0} (a quarter below {At(sittingNeutral, 0.25):F0}, a quarter above {At(sittingNeutral, 0.75):F0})");
        }

        // How the offers for one more home spread, beside the rent paid: for each of up
        // to 60 occupied buildings, every recent seeker's offer for a home like it. The
        // land value rule uses the highest; this shows how far that is from the rest.
        private void OfferSpread(HousingProjection.View view)
        {
            var em = EntityManager;
            var highest = new List<double>(); var middles = new List<double>(); var rents = new List<double>();
            var counts = new List<double>(); var above = new List<double>();
            int looked = 0, none = 0;
            using (var all = households.ToEntityArray(Allocator.Temp))
            {
                var seen = new HashSet<Entity>();
                foreach (var household in all)
                {
                    if (looked >= 60) break;
                    var renter = em.GetComponentData<PropertyRenter>(household);
                    var home = renter.m_Property;
                    if (home == Entity.Null || !em.HasComponent<ResidentialProperty>(home) || !em.HasComponent<Building>(home) || !seen.Add(home)) continue;
                    looked++;
                    var offers = housing.OneMoreOffers(view, home);
                    if (offers.Count == 0) { none++; continue; }
                    highest.Add(offers[0]); middles.Add(offers[offers.Count / 2]); rents.Add(renter.m_Rent);
                    counts.Add(offers.Count); above.Add(offers.Count(o => o > renter.m_Rent));
                }
            }
            static double Mid(List<double> v) { v.Sort(); return v.Count > 0 ? v[v.Count / 2] : 0; }
            var incomes = view.Seekers.Where(s => !s.NeedsSupport).Select(s => s.Income).OrderBy(v => v).ToList();
            var scores = view.ResidentScores;
            Mod.Log.Info($"prediction-check home offer spread: one more home like each of {looked} occupied buildings, {none} with no offer; in the middle building " +
                         $"{Mid(counts):F0} seekers offer and {Mid(above):F0} of them offer more than the rent paid; rent paid {Mid(rents):F0}, highest offer {Mid(highest):F0}, middle offer {Mid(middles):F0}; " +
                         $"seekers' incomes from {(incomes.Count > 0 ? incomes[0] : 0):F0} to {(incomes.Count > 0 ? incomes[incomes.Count - 1] : 0):F0}, middle {(incomes.Count > 0 ? incomes[incomes.Count / 2] : 0):F0}; " +
                         (scores.Count > 0 ? $"residents' homes score from {scores[scores.Count / 10]:F0} (a tenth are below) to {scores[scores.Count - 1 - scores.Count / 10]:F0} (a tenth are above), middle {scores[scores.Count / 2]:F0}" : "no resident's home scored"));
        }

        private void Homes(uint frame, EconomyParameterData economy)
        {
            var em = EntityManager;
            if (forecast != null && forecast.Count > 0)
            {
                int free = 0, picked = 0, pickedFree = 0, pickedHomes = 0, moved = 0, movedIntoPicked = 0, gotSome = 0, both = 0;
                foreach (var f in forecast)
                {
                    if (!em.Exists(f.Building)) continue;
                    int gained = Math.Max(0, Math.Min(f.Free, HouseholdsIn(em, f.Building) - f.Households));
                    free += f.Free; moved += gained;
                    if (gained > 0) gotSome++;
                    if (f.Taken > 0)
                    {
                        picked++; pickedFree += f.Free; pickedHomes += f.Taken; movedIntoPicked += gained;
                        if (gained > 0) both++;
                    }
                }
                double days = unchecked(frame - forecastFrame) / (double)GameReads.FramesPerDay;
                double byChance = free > 0 ? moved * (double)pickedFree / free : 0;
                Mod.Log.Info($"prediction-check homes: {days:F2} days ago {forecast.Count} buildings had {free} free homes and the projection had recent seekers take {pickedHomes} of them in {picked} buildings; " +
                             $"since then {moved} were taken in {gotSome} buildings, {movedIntoPicked} of them in buildings the projection picked ({both} buildings in common); " +
                             $"spread evenly over the free homes, {byChance:F1} would have gone to the picked buildings");
            }
            forecast = null;
            var view = housing.Build(economy);
            if (view == null) return;
            if (view.Seekers.Count > 0)
            {
                // What the households looking would offer, beside what residents pay.
                var offers = housing.OffersForTypical(view);
                var outcomes = view.Outcomes ?? HomeMarket.Settle(view.Seekers, view.Options, view.Score);
                int have = 0, housedNow = 0, none = 0, supported = 0, gone = 0;
                for (int h = 0; h < view.Seekers.Count; h++)
                {
                    if (view.Seekers[h].NeedsSupport) supported++;
                    if (!double.IsNegativeInfinity(view.Seekers[h].CurrentScore)) have++;
                    else if (outcomes[h].Housed) housedNow++;
                    else { none++; if (!em.Exists(view.Households[h].Household)) gone++; }
                }
                Mod.Log.Info($"prediction-check home offers: {view.Seekers.Count} recent seekers: {have} have a home, {housedNow} more would take a free one, {none} would be left with none ({gone} of those have left the city since); {supported} are supported and offer nothing; " +
                             $"{view.FreeNow} homes free, {view.UnderConstruction} being built; " +
                             (view.Typical.HasValue
                                 ? $"the typical home among {view.Residents} residents looked at scores {view.Typical.Value.Score:F0} and costs {view.Typical.Value.Cost:F0} a day with its bills; for one like it, " +
                                   (offers.Count > 0 ? $"{offers.Count} seekers would pay, rent and bills together, from {offers[0]:F0} to {offers[offers.Count - 1]:F0}, middle {offers[offers.Count / 2]:F0}" : "no seeker would offer anything")
                                 : "no resident's home to compare with"));
                OfferSpread(view);
                FillRents(view, economy);
            }
            if (view.Seekers.Count == 0 || view.Options.Count == 0) return;
            var taken = HomeMarket.Project(view.Seekers, view.Options, view.Score);
            forecast = new List<HomeForecast>();
            for (int o = 0; o < view.Options.Count; o++)
            {
                var building = view.Buildings[o];
                if (em.HasComponent<UnderConstruction>(building)) continue;
                forecast.Add(new HomeForecast { Building = building, Free = view.Options[o].Units, Households = HouseholdsIn(em, building), Taken = taken[o] });
            }
            forecastFrame = frame;
        }
    }
}
