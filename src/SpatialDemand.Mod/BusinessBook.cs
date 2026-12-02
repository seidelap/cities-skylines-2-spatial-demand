using System;
using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Transform = Game.Objects.Transform;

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
        }

        public struct Profile
        {
            public double Income, InputCost, Wages, Rent;
            public int Count;
            public string Source;
            // What companies of this kind make where they are now, by the game's figures.
            public double TypicalMargin => Income - InputCost - Wages - Rent;
        }

        private struct Transport { public float X, Z, PerUnit; }

        private EntityQuery companies;
        private ResourceSystem resourceSystem = null!;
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

        public IReadOnlyList<CompanyRecord> Records => records;
        public uint RefreshedFrame { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            resourceSystem = World.GetOrCreateSystemManaged<ResourceSystem>();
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
        }

        public void Refresh(uint frame)
        {
            var em = EntityManager;
            Forget();
            var prefabSums = new Dictionary<Entity, Profile>();
            var outputSums = new Dictionary<(Resource, bool), Profile>();
            var sectorSums = new Dictionary<bool, Profile>();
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
                    Output = process.m_Output.m_Resource, Commercial = commercial,
                };
                if (em.HasComponent<CompanyStatisticData>(company))
                {
                    var s = em.GetComponentData<CompanyStatisticData>(company);
                    record.Customers = s.m_MonthlyCustomerCount;
                    record.Income = s.m_Income;
                    record.InputCost = s.m_CostBuyResource;
                    record.Wages = s.m_WagePaid;
                    record.Rent = s.m_RentPaid;
                    Accumulate(prefabSums, prefab, record);
                    Accumulate(outputSums, (record.Output, commercial), record);
                    Accumulate(sectorSums, commercial, record);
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
            foreach (var p in prefabSums) byPrefab[p.Key] = Average(p.Value, "same type");
            foreach (var p in outputSums) byOutput[p.Key] = Average(p.Value, "same product");
            foreach (var p in sectorSums) bySector[p.Key] = Average(p.Value, "sector average");
            RefreshedFrame = frame;
        }

        private static void Accumulate<TKey>(Dictionary<TKey, Profile> sums, TKey key, CompanyRecord r)
        {
            sums.TryGetValue(key, out var p);
            p.Income += r.Income; p.InputCost += r.InputCost; p.Wages += r.Wages; p.Rent += r.Rent; p.Count++;
            sums[key] = p;
        }

        private static Profile Average(Profile sum, string source) => new Profile
        {
            Income = sum.Income / Math.Max(1, sum.Count), InputCost = sum.InputCost / Math.Max(1, sum.Count),
            Wages = sum.Wages / Math.Max(1, sum.Count), Rent = sum.Rent / Math.Max(1, sum.Count), Count = sum.Count, Source = source,
        };

        // What a business type usually earns and spends per day, from companies of the
        // same type, else of the same product and sector, else of the sector.
        public bool TryProfile(Entity prefab, Resource output, bool commercial, out Profile profile)
        {
            if (byPrefab.TryGetValue(prefab, out profile)) return true;
            if (byOutput.TryGetValue((output, commercial), out profile)) return true;
            return bySector.TryGetValue(commercial, out profile);
        }

        public double Price(Resource resource)
        {
            if (resource == Resource.NoResource) return 0;
            var lookup = GetComponentLookup<ResourceData>(true);
            return EconomyUtils.GetIndustrialPrice(resource, resourceSystem.GetPrefabs(), ref lookup);
        }

        private double NearbyTransport(Resource input, float x, float z, float radius)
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
            public double Advantage => Quote.Margin - TypicalMargin;
            public double GrossAdvantage => Quote.Gross - TypicalMargin;
        }

        // A business type's quote at a site. Households near the site and shop space under
        // construction there come from the site records.
        public bool TryQuote(Entity prefab, IndustrialProcessData process, bool commercial, float x, float z, double rent,
            float radius, IReadOnlyDictionary<(Entity edge, SiteUse use), SiteRecord> sites, out Explained result)
        {
            result = default;
            var output = process.m_Output.m_Resource;
            if (!TryProfile(prefab, output, commercial, out var profile)) return false;
            double revenue = profile.Income;
            double expected = double.NaN;
            if (commercial)
            {
                if (!sellersAround.TryGetValue((output, x, z, radius), out var sellers))
                {
                    foreach (var r in records)
                    {
                        if (!r.Commercial || r.Output != output) continue;
                        double dx = r.X - x, dz = r.Z - z;
                        double w = Nearby.Weight(Math.Sqrt(dx * dx + dz * dz), radius);
                        if (w <= 0) continue;
                        sellers.customers += w * r.Customers; sellers.sellers += w;
                    }
                    sellersAround[(output, x, z, radius)] = sellers;
                }
                if (!around.TryGetValue((x, z, radius), out var place))
                {
                    place = (Nearby.Around(sites.Values, SiteUse.Residential, x, z, radius).Occupied,
                             Nearby.Around(sites.Values, SiteUse.Commercial, x, z, radius).UnderConstruction);
                    around[(x, z, radius)] = place;
                }
                if (cityHouseholds == null)
                {
                    double households = 0;
                    foreach (var s in sites) if (s.Key.use == SiteUse.Residential) households += s.Value.Occupied;
                    cityHouseholds = households;
                }
                citySales.TryGetValue(output, out var sales);
                double perHousehold = cityHouseholds.Value > 0 ? sales.customers / cityHouseholds.Value : 0;
                expected = Commerce.ExpectedCustomers(sellers.customers, sellers.sellers, place.homes, perHousehold, place.shopSpaceBuilding);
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
            return true;
        }
    }
}
