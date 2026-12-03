using System;
using System.Collections.Generic;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Transform = Game.Objects.Transform;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Shared read-only service: what every placed company sells, earns and spends, and
    // where, read from the game's company statistics. The game refreshes those once a
    // game day: customers and input purchases are the last day's, income, input cost
    // and wages are the game's per-day estimate for that company. Quotes for a business
    // type at a site are built from these. It never writes to the game.
    public partial class BusinessBook : GameSystemBase
    {
        public struct CompanyRecord
        {
            public Entity Entity, Prefab;
            public float X, Z;
            public Resource Output;
            public bool Commercial;
            public double Customers, Income, InputCost, Wages, Rent;
            public bool HasStatistics;
            // For the staffing projection: who works there now and in what building.
            public IndustrialProcessData Process;
            public Entity BuildingPrefab, Edge;
            public float CurvePos;
            public int Workers, MaxWorkers, Level;
            public double ProjectedMargin;
            // For quotes that follow the game's accounts: the company's day by the
            // game's settlement rules, from the state it is in now.
            public Entity Building;
            public int Renters;
            public bool HasLedger;
            public LedgerBasis Basis;
            public SiteQuote Ledger;
            // The building's efficiency with every factor, and with only the factors
            // that belong to the place (not to this company's staff or stock).
            public double Efficiency, PlaceEfficiency;
            // Wages by job level alone, as the game's statistics and tax formula count them.
            public double FormulaWages;
            // The game's own running figures: tax per day, money spent buying yesterday.
            public double TaxPaid, Purchases;
            // Units a day the shop was seen to sell, once watched long enough.
            public double? MeasuredUnits;
            // Money it took per unit sold, as measured.
            public double? TakingsPerUnit;
            // The mod's own local wage premium there, as a share of wages, while it is paid.
            public double WagePremium;
        }

        // Where a quote is for: a position, its rent, and the building and street there.
        public struct Place
        {
            public float X, Z;
            public double Rent;
            public Entity BuildingPrefab, Edge;
            public float CurvePos;
            // The building itself where it exists already; none for a proposal.
            public Entity Building;
        }

        public struct Profile
        {
            public double Income, InputCost, Wages, Rent;
            public int Count;
            public string Source;
            // What companies of this kind make where they are now, by the game's figures.
            public double TypicalMargin => Income - InputCost - Wages - Rent;
            // The same, worked out by the staffing projection's formulas from the staff
            // those companies have now, so it compares like with like.
            public double ProjectedMargin;
            // For quotes that follow the game's accounts: the kind's usual staff, the
            // wages it pays, and its usual margin by the game's settlement rules.
            public double Workers, PaidWages, LedgerMargin;
        }

        private struct Transport { public float X, Z, PerUnit; }

        private EntityQuery companies;
        private ResourceSystem resourceSystem = null!;
        private LabourMarket labour = null!;
        private CitySystem citySystem = null!;
        private SalesMeterSystem sales = null!;
        private LocalWageSystem localWages = null!;
        private TaxSystem taxSystem = null!;
        private EconomyParameterData economy;
        private bool staffingReady, ledgerReady;
        private float feeElectricity, feeWater, feeGarbage;
        // What sellers charged on top of the price, where buyers of each input are.
        private readonly Dictionary<Resource, List<Transport>> paid = new Dictionary<Resource, List<Transport>>();
        private readonly Dictionary<(bool, float, float, float), double> efficiencyAround = new Dictionary<(bool, float, float, float), double>();
        // Units sold a day by shops that have been watched, for each product, and the
        // fees renters of each sector pay by their buildings' meters.
        private readonly Dictionary<Resource, double> cityUnits = new Dictionary<Resource, double>();
        private readonly Dictionary<(Resource, float, float, float), (double units, double sellers)> unitsAround = new Dictionary<(Resource, float, float, float), (double, double)>();
        private readonly Dictionary<bool, (double sum, int count)> meteredFees = new Dictionary<bool, (double, int)>();
        // For each product, the share of shop units that sold at the producer price.
        private readonly Dictionary<Resource, double> passingShare = new Dictionary<Resource, double>();
        private double passingShareAll;
        private readonly List<CompanyRecord> records = new List<CompanyRecord>();
        private readonly Dictionary<Resource, List<Transport>> transport = new Dictionary<Resource, List<Transport>>();
        private readonly Dictionary<Entity, Profile> byPrefab = new Dictionary<Entity, Profile>();
        private readonly Dictionary<(Resource, bool), Profile> byOutput = new Dictionary<(Resource, bool), Profile>();
        private readonly Dictionary<bool, Profile> bySector = new Dictionary<bool, Profile>();
        private readonly Dictionary<Resource, (double customers, double income, int sellers)> citySales = new Dictionary<Resource, (double, double, int)>();
        // Worked out once per refresh rather than once per quote: every type quoted at
        // the same place sees the same homes and shop space, and every seller of the
        // same product the same customers.
        private double? cityHouseholds;
        private readonly Dictionary<(float, float, float), (double homes, double shopSpaceBuilding)> around = new Dictionary<(float, float, float), (double, double)>();
        private readonly Dictionary<(Resource, float, float, float), (double customers, double sellers)> sellersAround = new Dictionary<(Resource, float, float, float), (double, double)>();

        // Kept between refreshes so that a large city does not pay for the same work
        // at every pass: quotes already worked out, and for each place the averages
        // over the companies around it. While a refresh is running none of these is
        // used, since the records they are taken from are still being filled in.
        private struct QuoteKey : IEquatable<QuoteKey>
        {
            public Entity Prefab, BuildingPrefab, Edge, Building;
            public float X, Z, CurvePos, Radius;
            public double Rent;
            public int Flags;
            public bool Equals(QuoteKey o) =>
                Prefab == o.Prefab && X == o.X && Z == o.Z && Rent == o.Rent && BuildingPrefab == o.BuildingPrefab && Edge == o.Edge &&
                Building == o.Building && CurvePos == o.CurvePos && Radius == o.Radius && Flags == o.Flags;
            public override bool Equals(object? o) => o is QuoteKey k && Equals(k);
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Prefab.Index;
                    h = h * 397 ^ X.GetHashCode(); h = h * 397 ^ Z.GetHashCode(); h = h * 397 ^ Rent.GetHashCode();
                    h = h * 397 ^ BuildingPrefab.Index; h = h * 397 ^ Flags;
                    return h;
                }
            }
        }
        private struct Point { public float X, Z; public double Value; }
        private readonly Dictionary<QuoteKey, (bool ok, Explained result)> quotes = new Dictionary<QuoteKey, (bool, Explained)>();
        private readonly Dictionary<(Resource, float, float, float), double> transportAround = new Dictionary<(Resource, float, float, float), double>();
        private readonly Dictionary<(Resource, float, float, float), double> paidAround = new Dictionary<(Resource, float, float, float), double>();
        private readonly Dictionary<(float, float, float), double> premiumAround = new Dictionary<(float, float, float), double>();
        private readonly List<Point> premiumPoints = new List<Point>();
        private readonly List<Point>[] efficiencyPoints = { new List<Point>(), new List<Point>() };
        private readonly Dictionary<Resource, List<Point>> sellerPoints = new Dictionary<Resource, List<Point>>();
        private bool refreshing, pointsBuilt;

        public IReadOnlyList<CompanyRecord> Records => records;
        public uint RefreshedFrame { get; private set; }

        // How long the records are kept before they are read again. Reading them takes
        // time in proportion to the number of companies, so a large city reads them
        // less often: every 256 frames up to 400 companies, then in proportion, and at
        // least 32 times a game day.
        public uint RefreshInterval => (uint)Math.Min(8192, Math.Max(256, (long)records.Count * 256 / 400));

        private void DropKept()
        {
            quotes.Clear(); transportAround.Clear(); paidAround.Clear(); premiumAround.Clear();
            premiumPoints.Clear(); efficiencyPoints[0].Clear(); efficiencyPoints[1].Clear(); sellerPoints.Clear();
            pointsBuilt = false;
        }

        // The few figures the averages around a place need from each company, set out
        // once per refresh so the averages do not walk the full records.
        private void BuildPoints()
        {
            if (pointsBuilt) return;
            pointsBuilt = true;
            foreach (var r in records)
            {
                if (r.WagePremium != 0) premiumPoints.Add(new Point { X = r.X, Z = r.Z, Value = r.WagePremium });
                if (r.PlaceEfficiency > 0) efficiencyPoints[r.Commercial ? 1 : 0].Add(new Point { X = r.X, Z = r.Z, Value = r.PlaceEfficiency });
                if (r.Commercial)
                {
                    if (!sellerPoints.TryGetValue(r.Output, out var list)) sellerPoints[r.Output] = list = new List<Point>();
                    list.Add(new Point { X = r.X, Z = r.Z, Value = r.Customers });
                }
            }
        }

        protected override void OnCreate()
        {
            base.OnCreate();
            resourceSystem = World.GetOrCreateSystemManaged<ResourceSystem>();
            labour = World.GetOrCreateSystemManaged<LabourMarket>();
            citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            sales = World.GetOrCreateSystemManaged<SalesMeterSystem>();
            localWages = World.GetOrCreateSystemManaged<LocalWageSystem>();
            taxSystem = World.GetOrCreateSystemManaged<TaxSystem>();
            companies = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<PropertyRenter>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Companies.StorageCompany>() },
            });
            Enabled = false;
        }

        protected override void OnUpdate() { }

        // Records belong to the city they were read from; the next one is read afresh.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Forget();
            RefreshedFrame = 0;
        }

        private void Forget()
        {
            records.Clear(); transport.Clear(); byPrefab.Clear(); byOutput.Clear(); bySector.Clear(); citySales.Clear();
            cityHouseholds = null; around.Clear(); sellersAround.Clear();
            paid.Clear(); efficiencyAround.Clear();
            cityUnits.Clear(); unitsAround.Clear(); meteredFees.Clear();
            passingShare.Clear(); passingShareAll = 0;
            staffingReady = false; ledgerReady = false;
            DropKept();
        }

        // Quotes always use the staffing projection and follow the game's accounts.
        // Both were settings while they were being checked against the game; with
        // either off, rents and placements went by figures that are not money.
        public static CapabilityMode StaffingMode => CapabilityMode.Apply;
        public static CapabilityMode LedgerMode => CapabilityMode.Apply;
        // The money is real, so decisions go by what a business would have left, not
        // by how its kind is doing.
        public static bool ByProfit => true;
        private static bool LedgerWanted => true;
        public LabourMarket Labour => labour;
        public EconomyParameterData Economy => economy;
        public bool StaffingReady => staffingReady;
        public bool LedgerReady => ledgerReady;

        public void Refresh(uint frame)
        {
            var em = EntityManager;
            Forget();
            refreshing = true;
            try { RefreshRecords(frame, em); }
            finally { refreshing = false; DropKept(); }
        }

        private void RefreshRecords(uint frame, EntityManager em)
        {
            var prefabSums = new Dictionary<Entity, Profile>();
            var outputSums = new Dictionary<(Resource, bool), Profile>();
            var sectorSums = new Dictionary<bool, Profile>();
            var economyQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
            bool haveEconomy = !economyQuery.IsEmptyIgnoreFilter;
            if (haveEconomy) economy = economyQuery.GetSingleton<EconomyParameterData>();
            if (StaffingMode != CapabilityMode.Off && haveEconomy)
            {
                labour.Refresh(frame);
                staffingReady = true;
            }
            var city = citySystem.City;
            if (LedgerWanted && haveEconomy && city != Entity.Null && em.HasBuffer<ServiceFee>(city))
            {
                var fees = em.GetBuffer<ServiceFee>(city, true);
                feeElectricity = ServiceFeeSystem.GetFee(PlayerResource.Electricity, fees);
                feeWater = ServiceFeeSystem.GetFee(PlayerResource.Water, fees);
                feeGarbage = ServiceFeeSystem.GetFee(PlayerResource.Garbage, fees);
                ledgerReady = true;
            }
            using var entities = companies.ToEntityArray(Allocator.Temp);
            foreach (var company in entities)
            {
                var prefab = em.GetComponentData<PrefabRef>(company).m_Prefab;
                if (!em.HasComponent<IndustrialProcessData>(prefab)) continue;
                var property = em.GetComponentData<PropertyRenter>(company).m_Property;
                if (property == Entity.Null || !em.HasComponent<Transform>(property)) continue;
                var position = em.GetComponentData<Transform>(property).m_Position;
                var process = em.GetComponentData<IndustrialProcessData>(prefab);
                bool commercial = em.HasComponent<ServiceAvailable>(company);
                var record = new CompanyRecord
                {
                    Entity = company, Prefab = prefab, X = position.x, Z = position.z,
                    Output = process.m_Output.m_Resource, Commercial = commercial, Process = process,
                    Workers = em.HasBuffer<Employee>(company) ? em.GetBuffer<Employee>(company, true).Length : 0,
                    MaxWorkers = em.HasComponent<WorkProvider>(company) ? em.GetComponentData<WorkProvider>(company).m_MaxWorkers : 0,
                };
                if (em.HasComponent<PrefabRef>(property))
                {
                    record.BuildingPrefab = em.GetComponentData<PrefabRef>(property).m_Prefab;
                    record.Level = LabourMarket.LevelOf(em, record.BuildingPrefab);
                }
                if (em.HasComponent<Building>(property))
                {
                    var building = em.GetComponentData<Building>(property);
                    record.Edge = building.m_RoadEdge; record.CurvePos = building.m_CurvePosition;
                }
                record.Building = property;
                if (ledgerReady) ReadAccounts(company, ref record);
                if (em.HasComponent<CompanyStatisticData>(company))
                {
                    var s = em.GetComponentData<CompanyStatisticData>(company);
                    record.Customers = s.m_MonthlyCustomerCount;
                    record.Income = s.m_Income;
                    record.InputCost = s.m_CostBuyResource;
                    record.Wages = s.m_WagePaid;
                    record.Rent = s.m_RentPaid;
                    record.HasStatistics = true;
                    if (commercial)
                    {
                        citySales.TryGetValue(record.Output, out var sales);
                        citySales[record.Output] = (sales.customers + record.Customers, sales.income + record.Income, sales.sellers + 1);
                    }
                }
                records.Add(record);
                if (em.HasBuffer<TradeCost>(company))
                {
                    var costs = em.GetBuffer<TradeCost>(company, true);
                    for (int i = 0; i < costs.Length; i++)
                    {
                        if (costs[i].m_BuyCost <= 0) continue;
                        if (!transport.TryGetValue(costs[i].m_Resource, out var list)) transport[costs[i].m_Resource] = list = new List<Transport>();
                        list.Add(new Transport { X = position.x, Z = position.z, PerUnit = costs[i].m_BuyCost });
                    }
                }
            }
            if (ledgerReady) MeasurePassingShare();
            // City sales are complete now, so each company's own margin can be projected.
            for (int i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (!record.HasStatistics) continue;
                if (staffingReady) record.ProjectedMargin = ProjectedMarginOf(record);
                if (ledgerReady) SettleAccounts(ref record);
                records[i] = record;
                Accumulate(prefabSums, record.Prefab, record);
                Accumulate(outputSums, (record.Output, record.Commercial), record);
                Accumulate(sectorSums, record.Commercial, record);
            }
            foreach (var p in prefabSums) byPrefab[p.Key] = Average(p.Value, "same type");
            foreach (var p in outputSums) byOutput[p.Key] = Average(p.Value, "same product");
            foreach (var p in sectorSums) bySector[p.Key] = Average(p.Value, "sector average");
            RefreshedFrame = frame;
        }

        private static void Accumulate<TKey>(Dictionary<TKey, Profile> sums, TKey key, CompanyRecord r)
        {
            sums.TryGetValue(key, out var p);
            p.Income += r.Income; p.InputCost += r.InputCost; p.Wages += r.Wages; p.Rent += r.Rent; p.ProjectedMargin += r.ProjectedMargin; p.Count++;
            p.Workers += r.Workers; p.PaidWages += r.Basis.Wages; p.LedgerMargin += r.Ledger.Margin;
            sums[key] = p;
        }

        private static Profile Average(Profile sum, string source) => new Profile
        {
            Income = sum.Income / Math.Max(1, sum.Count), InputCost = sum.InputCost / Math.Max(1, sum.Count),
            Wages = sum.Wages / Math.Max(1, sum.Count), Rent = sum.Rent / Math.Max(1, sum.Count), Count = sum.Count, Source = source,
            ProjectedMargin = sum.ProjectedMargin / Math.Max(1, sum.Count),
            Workers = sum.Workers / Math.Max(1, sum.Count), PaidWages = sum.PaidWages / Math.Max(1, sum.Count),
            LedgerMargin = sum.LedgerMargin / Math.Max(1, sum.Count),
        };

        // What a company makes by the projection's formulas from the staff it has now:
        // output at full building efficiency, inputs for that output, and the wages and
        // rent it actually pays.
        private double ProjectedMarginOf(CompanyRecord r)
        {
            int production = labour.ProductionAt(r.Prefab, r.Process, r.Commercial, r.Workers, Math.Max(1, r.Level), economy);
            var (revenue, inputs) = Money(r.Process, r.Commercial, production, SalesRevenue(r.Output, r.Customers), 1);
            return revenue - inputs - r.Wages - r.Rent;
        }

        // Money a shop takes from a number of customers, by the city's figures for that
        // product. Not a number where the city has no sales of it.
        private double SalesRevenue(Resource output, double customers)
        {
            citySales.TryGetValue(output, out var sales);
            return sales.customers > 0 ? customers * sales.income / sales.customers : double.NaN;
        }

        public double MarketPrice(Resource resource)
        {
            if (resource == Resource.NoResource) return 0;
            var lookup = GetComponentLookup<ResourceData>(true);
            return EconomyUtils.GetMarketPrice(resource, resourceSystem.GetPrefabs(), ref lookup);
        }

        // Revenue and input cost for a day's output. Industry and offices sell all they
        // make; a shop sells what its customers buy, up to what its staff can serve.
        private (double revenue, double inputs) Money(IndustrialProcessData process, bool commercial, double production, double salesRevenue, double inputFactor)
        {
            var output = process.m_Output.m_Resource;
            double price = commercial ? MarketPrice(output) : Price(output);
            double capacity = production * price;
            double revenue = commercial && !double.IsNaN(salesRevenue) ? Math.Min(salesRevenue, capacity) : capacity;
            double units = price > 0 ? revenue / price : 0;
            double inputsPerUnit = process.m_Output.m_Amount > 0
                ? (process.m_Input1.m_Amount * Price(process.m_Input1.m_Resource) + process.m_Input2.m_Amount * Price(process.m_Input2.m_Resource)) / process.m_Output.m_Amount
                : 0;
            return (revenue, units * inputsPerUnit * inputFactor);
        }

        // What a business type usually earns and spends per day, from companies of the
        // same type, else of the same product and sector, else of the sector.
        public bool TryProfile(Entity prefab, Resource output, bool commercial, out Profile profile)
        {
            if (byPrefab.TryGetValue(prefab, out profile)) return true;
            if (byOutput.TryGetValue((output, commercial), out profile)) return true;
            return bySector.TryGetValue(commercial, out profile);
        }

        // Whether any company of the sector has figures to judge its kind by.
        public bool HasProfile(bool commercial) => bySector.ContainsKey(commercial);

        public double Price(Resource resource)
        {
            if (resource == Resource.NoResource) return 0;
            var lookup = GetComponentLookup<ResourceData>(true);
            return EconomyUtils.GetIndustrialPrice(resource, resourceSystem.GetPrefabs(), ref lookup);
        }

        private double NearbyTransport(Resource input, float x, float z, float radius)
        {
            if (refreshing) return NearbyTransportNow(input, x, z, radius);
            if (!transportAround.TryGetValue((input, x, z, radius), out double known))
                transportAround[(input, x, z, radius)] = known = NearbyTransportNow(input, x, z, radius);
            return known;
        }

        private double NearbyTransportNow(Resource input, float x, float z, float radius)
        {
            if (!transport.TryGetValue(input, out var list)) return 0;
            double sum = 0, weight = 0;
            foreach (var t in list)
            {
                double dx = t.X - x, dz = t.Z - z;
                double w = Nearby.Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                if (w <= 0) continue;
                sum += w * t.PerUnit; weight += w;
            }
            return weight > 0 ? sum / weight : 0;
        }

        // A quote, and how it compares with what the type makes where its kind is now.
        // The game's statistics can show whole sectors losing money (a young city pays
        // wages above the estimated income), so absolute margins cannot decide where a
        // company goes; what the site adds over its kind's usual outcome can.
        public struct Explained
        {
            public SiteQuote Quote;
            public double ExpectedCustomers;
            public string ProfileSource;
            public double TypicalMargin;
            // Set when the quote came from the staffing projection.
            public LabourMarket.Projection? Staff;
            // Set when the quote follows the game's accounts.
            public LedgerBasis? Basis;
            public double Advantage => Quote.Margin - TypicalMargin;
            public double GrossAdvantage => Quote.Gross - TypicalMargin;
            // What a decision goes by: money left after rent where the quote follows the
            // game's accounts, otherwise the advantage over the kind's usual margin.
            public double Decision => Basis.HasValue ? Quote.Margin : Advantage;
        }

        // A business type's quote at a place. Households near it and shop space under
        // construction there come from the site records. With the staffing projection
        // applied (or asked for), revenue, inputs and wages follow the staff the business
        // could expect there, and it is compared with its kind on the same footing.
        public bool TryQuote(Entity prefab, IndustrialProcessData process, bool commercial, Place place,
            float radius, IReadOnlyDictionary<(Entity edge, SiteUse use), SiteRecord> sites, out Explained result, bool? staffing = null, bool? ledger = null)
        {
            // The same type at the same place and rent gets the same quote until the
            // records are read again.
            var key = new QuoteKey
            {
                Prefab = prefab, BuildingPrefab = place.BuildingPrefab, Edge = place.Edge, Building = place.Building,
                X = place.X, Z = place.Z, CurvePos = place.CurvePos, Radius = radius, Rent = place.Rent,
                Flags = (commercial ? 1 : 0) | (staffing.HasValue ? (staffing.Value ? 2 : 4) : 0) | (ledger.HasValue ? (ledger.Value ? 8 : 16) : 0),
            };
            if (quotes.TryGetValue(key, out var kept)) { result = kept.result; return kept.ok; }
            bool ok = WorkOutQuote(prefab, process, commercial, place, radius, sites, out result, staffing, ledger);
            if (quotes.Count >= 100000) quotes.Clear();
            quotes[key] = (ok, result);
            return ok;
        }

        private bool WorkOutQuote(Entity prefab, IndustrialProcessData process, bool commercial, Place place,
            float radius, IReadOnlyDictionary<(Entity edge, SiteUse use), SiteRecord> sites, out Explained result, bool? staffing, bool? ledger)
        {
            float x = place.X, z = place.Z;
            double rent = place.Rent;
            result = default;
            var output = process.m_Output.m_Resource;
            if (!TryProfile(prefab, output, commercial, out var profile)) return false;
            double revenue = profile.Income;
            double expected = double.NaN;
            if (commercial)
            {
                if (!sellersAround.TryGetValue((output, x, z, radius), out var sellers))
                {
                    BuildPoints();
                    if (sellerPoints.TryGetValue(output, out var sellersOfIt))
                        foreach (var p in sellersOfIt)
                        {
                            double dx = p.X - x, dz = p.Z - z;
                            double w = Nearby.Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                            if (w <= 0) continue;
                            sellers.customers += w * p.Value; sellers.sellers += w;
                        }
                    sellersAround[(output, x, z, radius)] = sellers;
                }
                if (!around.TryGetValue((x, z, radius), out var nearby))
                {
                    nearby = (Nearby.Around(sites.Values, SiteUse.Residential, x, z, radius).Occupied,
                              Nearby.Around(sites.Values, SiteUse.Commercial, x, z, radius).UnderConstruction);
                    around[(x, z, radius)] = nearby;
                }
                if (cityHouseholds == null)
                {
                    double households = 0;
                    foreach (var s in sites) if (s.Key.use == SiteUse.Residential) households += s.Value.Occupied;
                    cityHouseholds = households;
                }
                citySales.TryGetValue(output, out var sales);
                double perHousehold = cityHouseholds.Value > 0 ? sales.customers / cityHouseholds.Value : 0;
                expected = Commerce.ExpectedCustomers(sellers.customers, sellers.sellers, nearby.homes, perHousehold, nearby.shopSpaceBuilding);
                // Money per customer from the game's own figures for sellers of this product.
                if (sales.customers > 0) revenue = expected * sales.income / sales.customers;
            }
            double factor = 1; int inputs = 0; double sumFactor = 0;
            foreach (var input in new[] { process.m_Input1.m_Resource, process.m_Input2.m_Resource })
            {
                if (input == Resource.NoResource) continue;
                inputs++;
                sumFactor += Industry.DeliveredInputCost(1, Price(input), NearbyTransport(input, x, z, radius));
            }
            if (inputs > 0) factor = sumFactor / inputs;
            result = new Explained
            {
                Quote = new SiteQuote { Revenue = revenue, InputCost = profile.InputCost * factor, Wages = profile.Wages, Rent = rent },
                ExpectedCustomers = expected,
                ProfileSource = profile.Source,
                TypicalMargin = profile.TypicalMargin,
            };
            bool project = staffing ?? StaffingMode == CapabilityMode.Apply;
            LabourMarket.Projection? staff = null;
            if (project && staffingReady && place.BuildingPrefab != Entity.Null)
            {
                staff = labour.Project(prefab, process, commercial, place.BuildingPrefab, place.Edge, place.CurvePos, economy);
                if (staff != null)
                {
                    double salesRevenue = commercial ? SalesRevenue(output, expected) : double.NaN;
                    var (projectedRevenue, projectedInputs) = Money(process, commercial, staff.ProductionPerDay, salesRevenue, factor);
                    result.Quote = new SiteQuote { Revenue = projectedRevenue, InputCost = projectedInputs, Wages = staff.WageBill, Rent = rent };
                    result.TypicalMargin = profile.ProjectedMargin;
                    result.Staff = staff;
                }
            }
            bool follow = ledger ?? LedgerMode == CapabilityMode.Apply;
            if (follow && ledgerReady && place.BuildingPrefab != Entity.Null && EntityManager.HasComponent<WorkplaceData>(prefab))
            {
                // What customers near the site would buy, in units: from what shops of
                // this product were seen to sell, else from the game's own figures.
                double demand = double.NaN;
                bool measured = false;
                if (commercial)
                {
                    var seen = UnitsExpected(output, x, z, radius, sites);
                    if (seen.HasValue) { demand = seen.Value; measured = true; }
                    else if (MarketPrice(output) > 0) demand = revenue / MarketPrice(output);
                }
                var basis = BasisAt(prefab, process, commercial, place, radius, profile, demand, measured, staff);
                result.Quote = Ledger.Day(basis);
                result.TypicalMargin = profile.LedgerMargin;
                result.Basis = basis;
            }
            return true;
        }

        // Units a day a new shop could expect near a place: what nearby shops of the
        // product sell, or what the homes nearby buy at the city's rate, shared with the
        // sellers there and the shop space being built. Null until some shop of the
        // product has been watched long enough. Uses the households counted for the
        // quote that is being made.
        private double? UnitsExpected(Resource output, float x, float z, float radius, IReadOnlyDictionary<(Entity edge, SiteUse use), SiteRecord> sites)
        {
            if (!cityUnits.TryGetValue(output, out double city) || !(city > 0)) return null;
            if (!unitsAround.TryGetValue((output, x, z, radius), out var near))
            {
                foreach (var r in records)
                {
                    if (!r.Commercial || r.Output != output || !r.MeasuredUnits.HasValue) continue;
                    double dx = r.X - x, dz = r.Z - z;
                    double w = Nearby.Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                    if (w <= 0) continue;
                    near.units += w * r.MeasuredUnits.Value; near.sellers += w;
                }
                unitsAround[(output, x, z, radius)] = near;
            }
            if (!around.TryGetValue((x, z, radius), out var place) || cityHouseholds == null) return null;
            double perHousehold = cityHouseholds.Value > 0 ? city / cityHouseholds.Value : 0;
            return Commerce.ExpectedCustomers(near.units, near.sellers, place.homes, perHousehold, place.shopSpaceBuilding);
        }

        // From the shops that have been watched: takings per unit against the full retail
        // price and the producer price, for each product and for all shops together.
        private void MeasurePassingShare()
        {
            var sums = new Dictionary<Resource, (double units, double takings, double retail, double producer)>();
            (double units, double takings, double retail, double producer) all = default;
            foreach (var r in records)
            {
                if (!r.Commercial || !r.MeasuredUnits.HasValue || !r.TakingsPerUnit.HasValue || !(r.MeasuredUnits.Value > 0)) continue;
                double units = r.MeasuredUnits.Value, producer = Price(r.Output) + r.Basis.OwnAddOn;
                double retail = (MarketPrice(r.Output) + r.Basis.OwnAddOn) * r.Basis.PriceFactor;
                sums.TryGetValue(r.Output, out var s);
                sums[r.Output] = (s.units + units, s.takings + units * r.TakingsPerUnit.Value, s.retail + units * retail, s.producer + units * producer);
                all = (all.units + units, all.takings + units * r.TakingsPerUnit.Value, all.retail + units * retail, all.producer + units * producer);
            }
            foreach (var kv in sums)
                passingShare[kv.Key] = Ledger.PassingShare(kv.Value.takings / kv.Value.units, kv.Value.retail / kv.Value.units, kv.Value.producer / kv.Value.units);
            passingShareAll = all.units > 0 ? Ledger.PassingShare(all.takings / all.units, all.retail / all.units, all.producer / all.units) : 0;
        }

        public double PassingShareOf(Resource output) => passingShare.TryGetValue(output, out double share) ? share : passingShareAll;

        private static bool Resells(IndustrialProcessData process) =>
            process.m_Input1.m_Resource == process.m_Output.m_Resource && process.m_Input2.m_Resource == Resource.NoResource &&
            process.m_Input1.m_Amount == process.m_Output.m_Amount;

        // The tax rate the game applies to a company's product. Its processing step
        // uses the industrial rate for offices too.
        private double TaxPercent(Resource output, bool commercial)
        {
            if (EconomyUtils.GetResourceIndex(output) < 0) return 0;
            var rates = taxSystem.GetTaxRates();
            return commercial ? TaxSystem.GetCommercialTaxRate(output, rates) : TaxSystem.GetIndustrialTaxRate(output, rates);
        }

        // Inputs for one unit of output at producer prices, and the add-on per unit
        // from the given add-on for each input.
        private (double perUnit, double addOn) InputsPerUnit(IndustrialProcessData process, double addOn1, double addOn2)
        {
            double made = process.m_Output.m_Amount;
            if (!(made > 0)) return (0, 0);
            double a1 = process.m_Input1.m_Resource == Resource.NoResource ? 0 : process.m_Input1.m_Amount / made;
            double a2 = process.m_Input2.m_Resource == Resource.NoResource ? 0 : process.m_Input2.m_Amount / made;
            return (a1 * Price(process.m_Input1.m_Resource) + a2 * Price(process.m_Input2.m_Resource), a1 * Math.Max(0, addOn1) + a2 * Math.Max(0, addOn2));
        }

        private static double NearbyAverage(Dictionary<Resource, List<Transport>> source, Resource resource, float x, float z, float radius, bool cityFallback)
        {
            if (!source.TryGetValue(resource, out var list) || list.Count == 0) return 0;
            double sum = 0, weight = 0, all = 0;
            foreach (var t in list)
            {
                all += t.PerUnit;
                double dx = t.X - x, dz = t.Z - z;
                double w = Nearby.Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                if (w <= 0) continue;
                sum += w * t.PerUnit; weight += w;
            }
            if (weight > 0) return sum / weight;
            return cityFallback ? all / list.Count : 0;
        }

        // The seller's add-on that buyers of an input near a place have been paying:
        // nothing from a factory or extractor, something from a warehouse or from outside.
        private double NearbyPaid(Resource input, float x, float z, float radius)
        {
            if (input == Resource.NoResource) return 0;
            if (refreshing) return NearbyAverage(paid, input, x, z, radius, cityFallback: true);
            if (!paidAround.TryGetValue((input, x, z, radius), out double known))
                paidAround[(input, x, z, radius)] = known = NearbyAverage(paid, input, x, z, radius, cityFallback: true);
            return known;
        }

        private static readonly EfficiencyFactor[] OwnFactors =
        {
            EfficiencyFactor.NotEnoughEmployees, EfficiencyFactor.SickEmployees, EfficiencyFactor.EmployeeHappiness, EfficiencyFactor.LackResources,
        };

        private (double all, double place) EfficiencyOf(Entity building)
        {
            var em = EntityManager;
            if (building == Entity.Null || !em.HasBuffer<Efficiency>(building)) return (1, 1);
            double all = 1, place = 1;
            foreach (var e in em.GetBuffer<Efficiency>(building, true))
            {
                double f = Math.Max(0, e.m_Efficiency);
                all *= f;
                if (Array.IndexOf(OwnFactors, e.m_Factor) < 0) place *= f;
            }
            return (all, place);
        }

        // The efficiency a building near a place gets from the place itself (power,
        // water, services, city bonuses), from the occupied company buildings around it.
        private double EfficiencyAt(float x, float z, float radius, bool commercial)
        {
            if (efficiencyAround.TryGetValue((commercial, x, z, radius), out double known)) return known;
            double sum = 0, weight = 0, all = 0; int n = 0;
            BuildPoints();
            foreach (var p in efficiencyPoints[commercial ? 1 : 0])
            {
                all += p.Value; n++;
                double dx = p.X - x, dz = p.Z - z;
                double w = Nearby.Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                if (w <= 0) continue;
                sum += w * p.Value; weight += w;
            }
            double result = weight > 0 ? sum / weight : n > 0 ? all / n : 1;
            efficiencyAround[(commercial, x, z, radius)] = result;
            return result;
        }

        private double PremiumAt(float x, float z, float radius)
        {
            BuildPoints();
            // No workplace pays a premium unless local wages is on.
            if (premiumPoints.Count == 0) return 0;
            if (premiumAround.TryGetValue((x, z, radius), out double known)) return known;
            double sum = 0, weight = 0;
            foreach (var p in premiumPoints)
            {
                double dx = p.X - x, dz = p.Z - z;
                double w = Nearby.Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                if (w <= 0) continue;
                sum += w * p.Value; weight += w;
            }
            return premiumAround[(x, z, radius)] = weight > 0 ? sum / weight : 0;
        }

        // City fees for power, water, sewage and garbage that one renter of a building
        // pays in a day. From the building's meters when it is running, otherwise from
        // what its type is rated to use.
        private double FeesOf(Entity building, Entity buildingPrefab, int renters, bool metered)
        {
            var em = EntityManager;
            if (buildingPrefab == Entity.Null || !em.HasComponent<ConsumptionData>(buildingPrefab)) return 0;
            var rated = em.GetComponentData<ConsumptionData>(buildingPrefab);
            double power = rated.m_ElectricityConsumption, water = 2.0 * rated.m_WaterConsumption;
            if (metered && building != Entity.Null)
            {
                if (em.HasComponent<ElectricityConsumer>(building)) power = em.GetComponentData<ElectricityConsumer>(building).m_FulfilledConsumption;
                if (em.HasComponent<WaterConsumer>(building))
                {
                    var w = em.GetComponentData<WaterConsumer>(building);
                    water = w.m_FulfilledFresh + w.m_FulfilledSewage;
                }
            }
            int share = Math.Max(1, renters);
            double garbage = rated.m_GarbageAccumulation * feeGarbage;
            bool mixed = em.HasComponent<BuildingPropertyData>(buildingPrefab) && PropertyUtils.IsMixedBuilding(em.GetComponentData<BuildingPropertyData>(buildingPrefab));
            garbage = mixed ? garbage * economy.m_MixedBuildingCompanyRentPercentage : garbage / share;
            return (power * feeElectricity + water * feeWater) / share + garbage;
        }

        private int UpkeepOf(Entity buildingPrefab) =>
            buildingPrefab != Entity.Null && EntityManager.HasComponent<ConsumptionData>(buildingPrefab)
                ? EntityManager.GetComponentData<ConsumptionData>(buildingPrefab).m_Upkeep : 0;

        // Renters sharing a building's bills once one more company is in it.
        private int RentersWith(Place place)
        {
            var em = EntityManager;
            bool standing = place.Building != Entity.Null && em.Exists(place.Building) && !em.HasComponent<UnderConstruction>(place.Building);
            if (standing && em.HasBuffer<Renter>(place.Building)) return em.GetBuffer<Renter>(place.Building, true).Length + 1;
            if (!em.HasComponent<BuildingPropertyData>(place.BuildingPrefab)) return 1;
            var property = em.GetComponentData<BuildingPropertyData>(place.BuildingPrefab);
            return PropertyUtils.IsMixedBuilding(property) ? property.m_ResidentialProperties + 1 : 1;
        }

        // First reading of a company's accounts: what can be read from the company and
        // its building alone.
        private void ReadAccounts(Entity company, ref CompanyRecord record)
        {
            var em = EntityManager;
            var process = record.Process;
            var output = record.Output;
            var basis = new LedgerBasis { Shop = record.Commercial, Resells = record.Commercial && Resells(process), PriceFactor = 1 };
            record.Renters = em.HasBuffer<Renter>(record.Building) ? Math.Max(1, em.GetBuffer<Renter>(record.Building, true).Length) : 1;
            (record.Efficiency, record.PlaceEfficiency) = EfficiencyOf(record.Building);
            if (record.Commercial && em.HasComponent<ServiceAvailable>(company) && em.HasComponent<ServiceCompanyData>(record.Prefab))
            {
                int most = em.GetComponentData<ServiceCompanyData>(record.Prefab).m_MaxService;
                if (most > 0) basis.PriceFactor = EconomyUtils.GetServicePriceMultiplier(em.GetComponentData<ServiceAvailable>(company).m_ServiceAvailable, most);
                // Over the time the shop was watched, where there is that much of it.
                basis.PriceFactor = sales.AverageFactor(company) ?? basis.PriceFactor;
                record.TakingsPerUnit = sales.TakingsPerUnit(company);
            }
            if (basis.Resells && em.HasBuffer<TradeCost>(company))
                basis.OwnAddOn = Math.Max(0, EconomyUtils.GetTradeCost(output, em.GetBuffer<TradeCost>(company, true)).m_BuyCost);

            // What the seller it last bought from charges on top of the price.
            double known1 = double.NaN, known2 = double.NaN;
            if (em.HasComponent<BuyingCompany>(company))
            {
                var partner = em.GetComponentData<BuyingCompany>(company).m_LastTradePartner;
                if (partner != Entity.Null && em.Exists(partner))
                {
                    Resource sells = Resource.NoResource;
                    bool anything = em.HasComponent<Game.Objects.OutsideConnection>(partner) || em.HasComponent<Game.Companies.StorageCompany>(partner);
                    if (!anything && em.HasComponent<PrefabRef>(partner))
                    {
                        var partnerPrefab = em.GetComponentData<PrefabRef>(partner).m_Prefab;
                        if (em.HasComponent<IndustrialProcessData>(partnerPrefab)) sells = em.GetComponentData<IndustrialProcessData>(partnerPrefab).m_Output.m_Resource;
                    }
                    bool hasCosts = em.HasBuffer<TradeCost>(partner);
                    double AddOn(Resource input)
                    {
                        if (input == Resource.NoResource) return double.NaN;
                        if (!hasCosts) return anything || sells == input ? 0 : double.NaN;
                        var costs = em.GetBuffer<TradeCost>(partner, true);
                        bool listed = false;
                        for (int i = 0; i < costs.Length; i++) if (costs[i].m_Resource == input) { listed = true; break; }
                        if (!(sells == input || (anything && listed))) return double.NaN;
                        return Math.Max(0, EconomyUtils.GetTradeCost(input, costs).m_BuyCost);
                    }
                    known1 = AddOn(process.m_Input1.m_Resource);
                    known2 = AddOn(process.m_Input2.m_Resource);
                    foreach (var (input, value) in new[] { (process.m_Input1.m_Resource, known1), (process.m_Input2.m_Resource, known2) })
                    {
                        if (double.IsNaN(value)) continue;
                        if (!paid.TryGetValue(input, out var list)) paid[input] = list = new List<Transport>();
                        list.Add(new Transport { X = record.X, Z = record.Z, PerUnit = (float)value });
                    }
                }
            }
            // Held until every company is read: an input with no known seller takes the
            // figure buyers near the company pay.
            basis.InputPerUnit = known1; basis.InputAddOnPerUnit = known2;

            double wages = 0, formula = 0;
            if (em.HasBuffer<Employee>(company))
                foreach (var employee in em.GetBuffer<Employee>(company, true))
                {
                    int wage = economy.GetWage(employee.m_Level);
                    formula += wage;
                    bool commuter = em.HasComponent<HouseholdMember>(employee.m_Worker) &&
                                    em.HasComponent<CommuterHousehold>(em.GetComponentData<HouseholdMember>(employee.m_Worker).m_Household);
                    wages += commuter ? Math.Round(wage * economy.m_CommuterWageMultiplier) : wage;
                }
            // The mod's own wage premium is money the company really pays.
            if ((Mod.Settings?.LocalWages ?? CapabilityMode.Off) == CapabilityMode.Apply && localWages.Premiums.TryGetValue(company, out double premium))
            {
                record.WagePremium = premium;
                wages += formula * premium;
            }
            basis.Wages = wages; basis.FormulaWages = formula;
            record.FormulaWages = formula;
            basis.Rent = em.GetComponentData<PropertyRenter>(company).m_Rent;
            basis.Upkeep = Ledger.Upkeep(UpkeepOf(record.BuildingPrefab), record.Renters);
            basis.Fees = FeesOf(record.Building, record.BuildingPrefab, record.Renters, metered: true);
            meteredFees.TryGetValue(record.Commercial, out var fees);
            meteredFees[record.Commercial] = (fees.sum + basis.Fees, fees.count + 1);
            if (record.Commercial)
            {
                record.MeasuredUnits = sales.UnitsPerDay(company);
                if (record.MeasuredUnits.HasValue)
                {
                    cityUnits.TryGetValue(output, out double units);
                    cityUnits[output] = units + record.MeasuredUnits.Value;
                }
            }
            basis.TaxPercent = TaxPercent(output, record.Commercial);
            if (em.HasComponent<TaxPayer>(company)) record.TaxPaid = em.GetComponentData<TaxPayer>(company).m_AverageTaxPaid;
            if (em.HasComponent<CompanyStatisticData>(company)) record.Purchases = em.GetComponentData<CompanyStatisticData>(company).m_MonthlyCostBuyingResources;
            record.Basis = basis;
        }

        // Second reading, once every company is known: units, prices and the day.
        private void SettleAccounts(ref CompanyRecord record)
        {
            var basis = record.Basis;
            var process = record.Process;
            float radius = Mod.Settings?.NearbyRadiusMetres ?? 500;
            double known1 = basis.InputPerUnit, known2 = basis.InputAddOnPerUnit;
            double addOn1 = double.IsNaN(known1) ? NearbyPaid(process.m_Input1.m_Resource, record.X, record.Z, radius) : known1;
            double addOn2 = double.IsNaN(known2) ? NearbyPaid(process.m_Input2.m_Resource, record.X, record.Z, radius) : known2;
            (basis.InputPerUnit, basis.InputAddOnPerUnit) = InputsPerUnit(process, addOn1, addOn2);
            basis.ProducerPrice = Price(record.Output);
            basis.RetailMarkup = record.Commercial ? Math.Max(0, MarketPrice(record.Output) - basis.ProducerPrice) : 0;
            if (record.Commercial) basis.PassingShare = PassingShareOf(record.Output);
            // The game's income figure is output for the day at the price it sells at.
            double price = record.Commercial ? MarketPrice(record.Output) : basis.ProducerPrice;
            double estimate = price > 0 ? record.Income / price : 0;
            // A shop sells what is bought, which its stock shows; the game's figure,
            // what it could serve, stands in until it has been watched long enough.
            basis.Units = record.MeasuredUnits ?? estimate;
            basis.Capacity = record.Commercial
                ? labour.ProductionAt(record.Prefab, process, true, record.Workers, Math.Max(1, record.Level), economy) * record.Efficiency
                : basis.Units;
            record.Basis = basis;
            record.Ledger = Ledger.Day(basis);
            record.HasLedger = true;
        }

        // The basis for a business type that is not at a place yet: the staff it could
        // expect or its kind's usual staff, what they could make or serve given the
        // efficiency buildings get around there, what customers near it would buy, and
        // the bills of the building.
        private LedgerBasis BasisAt(Entity prefab, IndustrialProcessData process, bool commercial, Place place, float radius,
            Profile profile, double demandUnits, bool measured, LabourMarket.Projection? staff)
        {
            var output = process.m_Output.m_Resource;
            int level = LabourMarket.LevelOf(EntityManager, place.BuildingPrefab);
            int workers = staff != null ? staff.Workers : (int)Math.Round(profile.Workers);
            var basis = new LedgerBasis { Shop = commercial, Resells = commercial && Resells(process), PriceFactor = 1 };
            basis.Capacity = labour.ProductionAt(prefab, process, commercial, workers, level, economy) * EfficiencyAt(place.X, place.Z, radius, commercial);
            basis.ProducerPrice = Price(output);
            if (commercial)
            {
                basis.RetailMarkup = Math.Max(0, MarketPrice(output) - basis.ProducerPrice);
                basis.PassingShare = PassingShareOf(output);
                double demand = double.IsNaN(demandUnits) ? basis.Capacity : Math.Max(0, demandUnits);
                // Sales are limited by what customers buy, not by what the staff can
                // serve: the game sells from stock even with its service used up. Only
                // the game's own estimate of demand is held to capacity.
                basis.Units = measured ? demand : Math.Min(demand, basis.Capacity);
                // Only what is served uses the shop's service and moves its price factor.
                basis.PriceFactor = Ledger.PriceFactor(basis.Capacity > 0 ? demand * (1 - basis.PassingShare) / basis.Capacity : 0);
                // The stocking cost shops of this product record near here, which the
                // game adds to what their customers pay.
                if (basis.Resells) basis.OwnAddOn = NearbyTransport(output, place.X, place.Z, radius);
            }
            else basis.Units = basis.Capacity;
            (basis.InputPerUnit, basis.InputAddOnPerUnit) = InputsPerUnit(process,
                NearbyPaid(process.m_Input1.m_Resource, place.X, place.Z, radius), NearbyPaid(process.m_Input2.m_Resource, place.X, place.Z, radius));
            basis.FormulaWages = staff != null ? staff.WageBill : profile.Wages;
            // With the wage premium that workplaces around the site are paying.
            basis.Wages = staff != null ? staff.WageBillPaid + staff.WageBill * PremiumAt(place.X, place.Z, radius) : profile.PaidWages;
            basis.Rent = place.Rent;
            int renters = RentersWith(place);
            basis.Upkeep = Ledger.Upkeep(UpkeepOf(place.BuildingPrefab), renters);
            // What renters of this sector pay by their meters; a building type's rated
            // use is far below what an occupied one draws.
            basis.Fees = meteredFees.TryGetValue(commercial, out var metered) && metered.count > 0
                ? metered.sum / metered.count : FeesOf(Entity.Null, place.BuildingPrefab, renters, metered: false);
            basis.TaxPercent = TaxPercent(output, commercial);
            return basis;
        }
    }
}
