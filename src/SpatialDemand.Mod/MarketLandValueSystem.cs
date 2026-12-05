using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Marks a street segment whose land value the market capability owns. It is not
    // saved: the value itself lives in the game's own LandValue component, which is.
    public struct MarketOwnedLandValue : IComponentData { }

    // Capability: market land value. One value per street segment, stepped about once a
    // game day: down while units there sit empty, up while the street is full and one
    // more unit would fill at a higher rent. A street with buildings under construction
    // does not step up until they fill. New streets start at their neighbours' average.
    //
    // Observe keeps the values in a shadow copy and logs them beside the game's. Apply
    // writes them to the game, takes those segments out of the game's land value update
    // (by giving its segment update a query that skips them), and switches the lot
    // ranking weights so contested streets rank first. Release hands the segments and the
    // weights back to the game. The record of each street (its value, how it last moved)
    // and the time of the last check are saved with the city.
    public partial class MarketLandValueSystem : CapabilitySystem, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        private sealed class Street
        {
            public double Value;
            public int EmptyDays;
            public uint LastStep;
            // Which way the value last moved, and whether anything stands on the street.
            public LandValueStep Last;
            public bool HasUnits;
            // Where the segment lies, so pieces of it can be recognised after a split.
            public Colossal.Mathematics.Bezier4x3 Line;
        }

        // A new segment whose middle lies this close to where a street lay before it went
        // or changed shape is a piece or a replacement of it.
        private const float SameStreetMetres = 8f;

        private EntityQuery edges, ownedEdges, buildings, preferences;
        private SimulationSystem simulation = null!;
        private LandValueSystem landValueSystem = null!;
        private HousingProjection housing = null!;
        private BusinessSiteMarket business = null!;
        private SeekerRecorder recorder = null!;
        private HouseholdCosts costs = null!;
        private TaxSystem taxes = null!;
        private readonly Dictionary<Entity, Street> streets = new Dictionary<Entity, Street>();
        private bool seeded;
        private FieldInfo? edgeGroupField;
        private EntityQuery originalEdgeGroup;
        private bool swapped;
        private ZonePreferenceData? originalWeights;
        private uint lastDaily = uint.MaxValue;

        protected override string CapabilityName => "market-land-value";
        protected override CapabilityMode RequestedMode => Mod.Settings?.MarketLandValue ?? CapabilityMode.Off;
        // The same interval as the game's land value update, so this runs on the same
        // frames, just before it. The tags that keep the game's update off the market's
        // segments are not saved, and this way they are back before the game's first
        // update after a load can pull every street toward its formula.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => GameReads.FramesPerDay / LandValueSystem.kUpdatesPerDay;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            landValueSystem = World.GetOrCreateSystemManaged<LandValueSystem>();
            housing = World.GetOrCreateSystemManaged<HousingProjection>();
            business = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
            recorder = World.GetOrCreateSystemManaged<SeekerRecorder>();
            costs = World.GetOrCreateSystemManaged<HouseholdCosts>();
            taxes = World.GetOrCreateSystemManaged<TaxSystem>();
            edges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<LandValue>(), ComponentType.ReadOnly<Curve>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            ownedEdges = GetEntityQuery(ComponentType.ReadOnly<MarketOwnedLandValue>());
            buildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Renter>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<ResidentialProperty>(), ComponentType.ReadOnly<CommercialProperty>(),
                    ComponentType.ReadOnly<IndustrialProperty>(), ComponentType.ReadOnly<OfficeProperty>(),
                },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>() },
            });
            preferences = GetEntityQuery(ComponentType.ReadWrite<ZonePreferenceData>());
            edgeGroupField = typeof(LandValueSystem).GetField("m_EdgeGroup", BindingFlags.Instance | BindingFlags.NonPublic);
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        public override void Maintain() { }

        // For the map view: every street the market tracks, in Observe or Apply.
        internal IEnumerable<(Entity edge, LandValueStep last, bool hasUnits, double value)> Streets()
        {
            foreach (var s in streets) yield return (s.Key, s.Value.Last, s.Value.HasUnits, s.Value.Value);
        }

        // The next city's streets are all seen for the first time and keep their values.
        protected override void ForgetCity()
        {
            streets.Clear();
            seeded = false;
            lastDaily = uint.MaxValue;
        }

        // Switched on again, every street is seen for the first time and keeps the value
        // the game has given it by then.
        protected override void SwitchedOff() => ForgetCity();

        public void SetDefaults(Context context) => ForgetCity();

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            var live = streets.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(SaveFormat);
            writer.Write(seeded);
            writer.Write(lastDaily);
            writer.Write(live.Count);
            foreach (var kv in live)
            {
                var street = kv.Value;
                writer.Write(kv.Key);
                writer.Write(street.Value); writer.Write(street.EmptyDays); writer.Write(street.LastStep);
                writer.Write((int)street.Last); writer.Write(street.HasUnits); writer.Write(street.Line);
            }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            ForgetCity();
            reader.Read(out int format);
            if (!KnownFormat(CapabilityName, format, SaveFormat)) return;
            reader.Read(out bool wasSeeded);
            reader.Read(out uint last);
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                var street = new Street();
                reader.Read(out Entity edge);
                reader.Read(out street.Value); reader.Read(out street.EmptyDays); reader.Read(out street.LastStep);
                reader.Read(out int step); reader.Read(out street.HasUnits); reader.Read(out street.Line);
                street.Last = (LandValueStep)step;
                if (edge != Entity.Null) streets[edge] = street;
            }
            // With the capability off nothing keeps these current, so they are not kept:
            // turned on later, it sees the city for the first time.
            if (RequestedMode == CapabilityMode.Off) { streets.Clear(); return; }
            seeded = wasSeeded && streets.Count > 0;
            lastDaily = last;
            Mod.Log.Info($"market-land-value read {streets.Count} streets' records from the save (format {format})");
        }

        public override void Release()
        {
            if (swapped && edgeGroupField != null)
            {
                edgeGroupField.SetValue(landValueSystem, originalEdgeGroup);
                swapped = false;
            }
            EntityManager.CompleteAllTrackedJobs();
            if (!ownedEdges.IsEmptyIgnoreFilter) EntityManager.RemoveComponent<MarketOwnedLandValue>(ownedEdges);
            if (originalWeights != null && !preferences.IsEmptyIgnoreFilter)
            {
                var restored = preferences.GetSingleton<ZonePreferenceData>();
                restored.m_ResidentialSignificanceLandValue = originalWeights.Value.m_ResidentialSignificanceLandValue;
                restored.m_IndustrialSignificanceLandValue = originalWeights.Value.m_IndustrialSignificanceLandValue;
                restored.m_CommercialSignificanceLandValue = originalWeights.Value.m_CommercialSignificanceLandValue;
                preferences.SetSingleton(restored);
                Mod.Log.Info("market-land-value released: segments and lot-ranking weights handed back to the game");
            }
            originalWeights = null;
        }

        public override void Run(bool apply)
        {
            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            using var all = edges.ToEntityArray(Allocator.Temp);
            using var values = edges.ToComponentDataArray<LandValue>(Allocator.Temp);
            using var curves = edges.ToComponentDataArray<Curve>(Allocator.Temp);
            // First sight of a city: every street keeps its value. Later arrivals are
            // either pieces of a street that was just split or replaced, which keep that
            // street's value, or new streets, which start at their neighbours' average.
            var positions = new Dictionary<Entity, float3>();
            for (int i = 0; i < all.Length; i++) positions[all[i]] = MathUtilsMid(curves[i]);
            var gone = streets.Where(s => !positions.ContainsKey(s.Key)).ToList();
            // Where every known street lay at the last pass. A new segment lying along
            // one of those lines is a piece or a replacement of that street, however the
            // game went about the split: reshaping the old segment, or replacing it.
            var former = new List<(Street street, Colossal.Mathematics.Bezier4x3 line)>();
            foreach (var g in gone) former.Add((g.Value, g.Value.Line));
            int reshaped = 0;
            for (int i = 0; i < all.Length; i++)
            {
                if (!streets.TryGetValue(all[i], out var before)) continue;
                former.Add((before, before.Line));
                if (math.distancesq(before.Line.a, curves[i].m_Bezier.a) > 0.01f || math.distancesq(before.Line.d, curves[i].m_Bezier.d) > 0.01f) reshaped++;
            }
            int kept = 0, inherited = 0, averaged = 0;
            double keptSum = 0;
            var detail = new List<string>();
            for (int i = 0; i < all.Length; i++)
            {
                if (streets.TryGetValue(all[i], out var known)) { known.Line = curves[i].m_Bezier; continue; }
                var here = positions[all[i]];
                Street? parent = null;
                float nearest = float.MaxValue;
                if (seeded)
                {
                    foreach (var f in former)
                    {
                        float d = Colossal.Mathematics.MathUtils.Distance(f.line.xz, here.xz, out _);
                        if (d < nearest) { nearest = d; parent = f.street; }
                    }
                    if (nearest >= SameStreetMetres) parent = null;
                }
                double start = MarketLandValue.StartFor(!seeded, values[i].m_LandValue, parent?.Value,
                    !seeded || parent != null ? Enumerable.Empty<double>()
                        : streets.Where(s => positions.TryGetValue(s.Key, out var p) && math.distance(p.xz, here.xz) < 300).Select(s => s.Value.Value));
                if (!seeded) { kept++; keptSum += start; } else if (parent != null) inherited++; else averaged++;
                if (seeded && detail.Count < 8)
                    detail.Add($"{all[i].Index}: {math.distance(curves[i].m_Bezier.a.xz, curves[i].m_Bezier.d.xz):F0} m long, {nearest:F0} m from where a street lay, game value {values[i].m_LandValue:F1} -> {start:F1}");
                streets[all[i]] = new Street { Value = start, EmptyDays = parent?.EmptyDays ?? 0, LastStep = frame, Line = curves[i].m_Bezier };
            }
            foreach (var g in gone) streets.Remove(g.Key);
            if (!seeded)
                Mod.Log.Info($"market-land-value first sight of this city: {kept} segments keep their own values, average {(kept > 0 ? keptSum / kept : 0):F2}");
            else if (inherited + averaged > 0 || gone.Count > 0 || reshaped > 0)
                Mod.Log.Info($"market-land-value street changes: {inherited} new segments kept the value of the street they were part of, {averaged} started at their neighbours' average; {gone.Count} segments gone, {reshaped} reshaped" +
                             (detail.Count > 0 ? "; " + string.Join("; ", detail) : ""));
            seeded = true;

            if (apply) TakeOwnership(all);
            // The first check comes one interval after the capability starts. A street steps
            // down only once it has been seen empty at two checks in a row.
            uint interval = (uint)(GameReads.FramesPerDay / Math.Max(1, Mod.Settings?.LandValueChecksPerDay ?? 1));
            if (lastDaily == uint.MaxValue) lastDaily = frame;
            if (unchecked(frame - lastDaily) >= interval)
            {
                lastDaily = frame;
                Daily(apply, frame);
            }
            if (apply)
            {
                // Keep the game's value equal to the market's, in case anything else wrote it.
                foreach (var s in streets)
                    if (em.Exists(s.Key) && em.HasComponent<LandValue>(s.Key))
                    {
                        var lv = em.GetComponentData<LandValue>(s.Key);
                        if (Math.Abs(lv.m_LandValue - s.Value.Value) > 0.01) { lv.m_LandValue = (float)s.Value.Value; em.SetComponentData(s.Key, lv); }
                    }
                ApplyWeights();
            }
        }

        private static float3 MathUtilsMid(Curve curve) => Colossal.Mathematics.MathUtils.Position(curve.m_Bezier, 0.5f);

        private void TakeOwnership(NativeArray<Entity> all)
        {
            var em = EntityManager;
            if (!swapped && edgeGroupField != null)
            {
                originalEdgeGroup = (EntityQuery)edgeGroupField.GetValue(landValueSystem);
                var skipping = em.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadWrite<LandValue>(), ComponentType.ReadOnly<Curve>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<MarketOwnedLandValue>() },
                });
                edgeGroupField.SetValue(landValueSystem, skipping);
                swapped = true;
                Mod.Log.Info("market-land-value applied: the game's segment update now skips segments the market owns");
            }
            else if (edgeGroupField == null)
                throw new InvalidOperationException("LandValueSystem.m_EdgeGroup not found in this game version; cannot take segments out of the game's update");
            var add = new List<Entity>();
            foreach (var e in all) if (!em.HasComponent<MarketOwnedLandValue>(e)) add.Add(e);
            if (add.Count > 0)
            {
                using var array = new NativeArray<Entity>(add.ToArray(), Allocator.Temp);
                em.AddComponent<MarketOwnedLandValue>(array);
            }
        }

        private void ApplyWeights()
        {
            if (preferences.IsEmptyIgnoreFilter) return;
            var current = preferences.GetSingleton<ZonePreferenceData>();
            if (originalWeights == null) originalWeights = current;
            float w = Mod.Settings?.RankingWeight ?? 1f;
            // Only the three land value weights are the mod's; the rest stay as the
            // game has them now.
            var wanted = current;
            wanted.m_ResidentialSignificanceLandValue = Math.Abs(originalWeights.Value.m_ResidentialSignificanceLandValue) * w;
            wanted.m_IndustrialSignificanceLandValue = Math.Abs(originalWeights.Value.m_IndustrialSignificanceLandValue) * w;
            wanted.m_CommercialSignificanceLandValue = 0f;
            if (current.m_ResidentialSignificanceLandValue != wanted.m_ResidentialSignificanceLandValue ||
                current.m_IndustrialSignificanceLandValue != wanted.m_IndustrialSignificanceLandValue ||
                current.m_CommercialSignificanceLandValue != wanted.m_CommercialSignificanceLandValue)
            {
                preferences.SetSingleton(wanted);
                Mod.Log.Info($"market-land-value lot-ranking weights set: residential {wanted.m_ResidentialSignificanceLandValue:F2}, industrial {wanted.m_IndustrialSignificanceLandValue:F2}, commercial 0 (were {originalWeights.Value.m_ResidentialSignificanceLandValue:F2}, {originalWeights.Value.m_IndustrialSignificanceLandValue:F2}, {originalWeights.Value.m_CommercialSignificanceLandValue:F2})");
            }
        }

        // What stands on one street: units and tenants for homes, shops, industry and
        // offices in that order, a building to stand for each, every building with its
        // use and units, and units being built.
        private sealed class OnStreet
        {
            public readonly int[] Units = new int[4], Occupied = new int[4];
            public readonly Entity[] Like = new Entity[4];
            public readonly List<(Entity building, Entity prefab, int use, int units)> Buildings = new List<(Entity, Entity, int, int)>();
            public int Building;
            public int Total => Units[0] + Units[1] + Units[2] + Units[3];
        }

        // Streets with every unit taken are what households and companies bid for. A
        // large city has thousands; each check looks at this many of them, a different
        // set each time, so that the check does not hold the game up. A street not
        // looked at gets no bid at that check and holds.
        private const int MaxHomeTargets = 3000, MaxBusinessTargets = 400;
        private uint checks;

        private static List<T> Thin<T>(List<T> all, int most, uint turn)
        {
            if (all.Count <= most) return all;
            var kept = new List<T>(most);
            double step = all.Count / (double)most, offset = turn % 89 / 89.0 * step;
            for (int i = 0; i < most; i++) kept.Add(all[(int)(offset + i * step) % all.Count]);
            return kept;
        }

        private void Daily(bool apply, uint frame)
        {
            checks++;
            var em = EntityManager;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            var rules = new LandValueRules
            {
                StepFraction = (Mod.Settings?.LandValueStepPercent ?? 5) / 100.0,
                Max = Mod.Settings?.LandValueMax ?? 10000,
                EmptyDaysBeforeStepDown = 2,
            };
            // What stands on each street: every building with its use, and by use the
            // units, the tenants and one building to stand for it.
            var units = new Dictionary<Entity, OnStreet>();
            using (var list = buildings.ToEntityArray(Allocator.Temp))
                foreach (var b in list)
                {
                    var edge = em.GetComponentData<Building>(b).m_RoadEdge;
                    if (edge == Entity.Null) continue;
                    var prefab = em.GetComponentData<PrefabRef>(b).m_Prefab;
                    bool uc = em.HasComponent<UnderConstruction>(b);
                    if (uc) { var next = em.GetComponentData<UnderConstruction>(b).m_NewPrefab; if (next != Entity.Null) prefab = next; }
                    if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                    int n = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties();
                    int taken = uc ? 0 : em.GetBuffer<Renter>(b, true).Length;
                    if (!units.TryGetValue(edge, out var u)) units[edge] = u = new OnStreet();
                    if (uc) { u.Building += n; continue; }
                    // A building with homes counts as homes, whatever else is in it.
                    int use = em.HasComponent<ResidentialProperty>(b) ? 0 : em.HasComponent<CommercialProperty>(b) ? 1 : em.HasComponent<OfficeProperty>(b) ? 3 : 2;
                    u.Units[use] += n; u.Occupied[use] += Math.Min(n, taken);
                    if (u.Like[use] == Entity.Null) u.Like[use] = b;
                    u.Buildings.Add((b, prefab, use, n));
                }
            HousingProjection.View? homes = null;
            BusinessSiteMarket.View? premises = null;
            Dictionary<Entity, BusinessBook.CompanyRecord>? books = null;
            costs.Refresh(frame);
            var workers = GetComponentLookup<Worker>(true);
            var citizens = GetComponentLookup<Citizen>(true);
            var health = GetComponentLookup<HealthProblem>(true);
            var students = GetComponentLookup<Game.Citizens.Student>(true);
            var rates = taxes.GetTaxRates();
            int up = 0, down = 0, held = 0, priced = 0, weighed = 0;
            double pullSum = 0;
            var reasons = new Dictionary<string, int>();
            // Homes: each seeker bids for one full street at most, so the bids are
            // gathered for all streets together before any street is looked at.
            var homeTargets = new List<HousingProjection.StreetTarget>();
            foreach (var entry in streets)
            {
                if (!units.TryGetValue(entry.Key, out var on) || on.Units[0] <= 0 || on.Occupied[0] < on.Units[0] || on.Building > 0) continue;
                var like = on.Like[0];
                homeTargets.Add(new HousingProjection.StreetTarget
                {
                    Street = entry.Key, Like = like,
                    Rent = Math.Max(1, GameReads.RentPerUnit(em, em.GetComponentData<PrefabRef>(like).m_Prefab, (float)entry.Value.Value, economy)),
                });
            }
            int fullHomeStreets = homeTargets.Count;
            homeTargets = Thin(homeTargets, MaxHomeTargets, checks);
            Dictionary<Entity, List<double>>? homeBids = null;
            if (homeTargets.Count > 0)
            {
                homes ??= housing.Build(economy);
                if (homes != null) homeBids = housing.StreetBids(homes, homeTargets);
            }
            priced += homeTargets.Count;
            // Business premises the same way: each company looking for premises bids for
            // one full street at most, and types that are not looking do not bid.
            var businessTargets = new List<BusinessSiteMarket.StreetTarget>();
            int businessUnits = 0;
            foreach (var entry in streets)
            {
                if (!units.TryGetValue(entry.Key, out var on) || on.Building > 0) continue;
                for (int use = 1; use < 4; use++)
                {
                    if (on.Units[use] <= 0 || on.Occupied[use] < on.Units[use]) continue;
                    var like = on.Like[use];
                    var likePrefab = em.GetComponentData<PrefabRef>(like).m_Prefab;
                    var pos = em.GetComponentData<Game.Objects.Transform>(like).m_Position;
                    businessTargets.Add(new BusinessSiteMarket.StreetTarget
                    {
                        Street = entry.Key, Use = use,
                        Place = new BusinessBook.Place { X = pos.x, Z = pos.z, BuildingPrefab = likePrefab, Edge = entry.Key, CurvePos = em.GetComponentData<Building>(like).m_CurvePosition },
                        Property = em.GetComponentData<BuildingPropertyData>(likePrefab),
                        Rent = Math.Max(1, GameReads.RentPerUnit(em, likePrefab, (float)entry.Value.Value, economy)),
                    });
                    businessUnits += on.Units[use];
                }
            }
            int fullBusinessStreets = businessTargets.Count;
            businessTargets = Thin(businessTargets, MaxBusinessTargets, checks);
            Dictionary<(Entity, int), List<double>>? businessBids = null;
            int businessBidders = 0;
            if (businessTargets.Count > 0)
            {
                premises ??= business.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
                businessBids = business.StreetBids(premises, businessTargets, out businessBidders);
            }
            priced += businessTargets.Count;
            var nextBusinessBid = new int[4];
            var homeLike = homeTargets.ToDictionary(t => t.Street, t => t);
            int cleared = 0;
            foreach (var entry in streets)
            {
                var street = entry.Value;
                units.TryGetValue(entry.Key, out var u);
                List<double>? streetHomeBids = null;
                double weighted = 0, weight = 0;
                bool someEmpty = false, emptyCounts = false;
                if (u != null)
                {
                    for (int use = 0; use < 4; use++)
                    {
                        nextBusinessBid[use] = 0;
                        if (u.Units[use] > 0 && u.Occupied[use] < u.Units[use]) someEmpty = true;
                    }
                    // An empty unit pulls down only once the street has been seen with
                    // empty units at two checks in a row: a building just finished is
                    // given until the next check to fill.
                    emptyCounts = someEmpty && street.EmptyDays + 1 >= rules.EmptyDaysBeforeStepDown;
                    // The bids for homes on this street, highest first, each set against one
                    // home: a street with ten homes needs ten bidders to be pulled up in full.
                    List<double>? onThisStreet = null;
                    homeBids?.TryGetValue(entry.Key, out onThisStreet);
                    streetHomeBids = onThisStreet;
                    int nextBid = 0;
                    // Every unit pulls on the street, weighted by the rent it stands for.
                    foreach (var (building, prefab, use, n) in u.Buildings)
                    {
                        double rent = Math.Max(1, GameReads.RentPerUnit(em, prefab, (float)street.Value, economy));
                        bool fills = u.Occupied[use] >= u.Units[use];
                        var renters = em.GetBuffer<Renter>(building, true);
                        int taken = Math.Min(n, renters.Length);
                        double bills = double.NaN;
                        for (int i = 0; i < taken; i++)
                        {
                            var renter = renters[i].m_Renter;
                            double? canPay = null, bid = null;
                            if (em.HasComponent<Household>(renter) && em.HasBuffer<HouseholdCitizen>(renter))
                            {
                                var members = em.GetBuffer<HouseholdCitizen>(renter, true);
                                // A household the game supports pays with money it does not have.
                                if (!CitizenUtils.IsHouseholdNeedSupport(members, ref citizens, ref students))
                                {
                                    if (double.IsNaN(bills)) bills = costs.HomeBills(building, prefab, economy);
                                    // The game lets it stay while the rent is below its income; the home's bills come first.
                                    canPay = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates) - bills;
                                }
                                bid = use == 0 && onThisStreet != null && nextBid < onThisStreet.Count ? onThisStreet[nextBid++] * rent : (double?)null;
                            }
                            else if (em.HasComponent<CompanyData>(renter))
                            {
                                if (books == null)
                                {
                                    premises ??= business.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
                                    books = new Dictionary<Entity, BusinessBook.CompanyRecord>();
                                    foreach (var r in business.Book.Records) if (r.HasLedger) books[r.Entity] = r;
                                }
                                // What the company has left before rent, where its accounts are read.
                                if (books.TryGetValue(renter, out var record)) canPay = record.Ledger.Gross;
                                // The bids for premises of this use on this street, highest first,
                                // each set against one unit. A shop inside a building of homes has
                                // no bid worked out.
                                if (use != 0 && businessBids != null && businessBids.TryGetValue((entry.Key, use), out var forUse) && nextBusinessBid[use] < forUse.Count)
                                    bid = forUse[nextBusinessBid[use]++] * rent;
                            }
                            weighted += rent * MarketLandValue.UnitPull(true, rent, fills, bid, canPay);
                            weight += rent;
                        }
                        if (n > taken)
                        {
                            if (emptyCounts) weighted -= rent * (n - taken);
                            weight += rent * (n - taken);
                        }
                    }
                }
                street.EmptyDays = someEmpty ? street.EmptyDays + 1 : 0;
                var (value, step, reason) = MarketLandValue.StepByPull(street.Value, weighted, weight, u?.Building ?? 0, rules);
                // A full home street with more bidders than homes goes toward the rent its
                // Nth highest bid would pay, N its homes: the more bid above the rent, the
                // further it goes.
                if (u != null && streetHomeBids != null && homeLike.TryGetValue(entry.Key, out var target))
                {
                    double? clearing = MarketLandValue.ClearingBid(streetHomeBids, u.Units[0]);
                    if (clearing.HasValue)
                    {
                        var prefab = em.GetComponentData<PrefabRef>(target.Like).m_Prefab;
                        double atZero = GameReads.RentPerUnit(em, prefab, 0, economy);
                        double perValue = (GameReads.RentPerUnit(em, prefab, 1000, economy) - atZero) / 1000;
                        double next = MarketLandValue.TowardClearing(Math.Min(rules.Max, Math.Max(rules.Min, street.Value)), target.Rent, clearing.Value * target.Rent, atZero, perValue, rules.Max);
                        if (next > value) { value = next; step = LandValueStep.Up; reason = "toward-clearing-bid"; cleared++; }
                    }
                }
                if (weight > 0) { pullSum += weighted / weight; weighed++; }
                reasons.TryGetValue(reason, out int count); reasons[reason] = count + 1;
                if (step == LandValueStep.Up) up++; else if (step == LandValueStep.Down) down++; else held++;
                street.Value = value;
                street.LastStep = frame;
                street.Last = step;
                street.HasUnits = u != null && u.Total > 0;
            }
            // How the bids for homes fell, for the log.
            string homeBidsText = "";
            if (homeBids != null)
            {
                var all = homeBids.Values.SelectMany(v => v).OrderBy(v => v).ToList();
                homeBidsText = all.Count == 0
                    ? $"no household bids for a home on any of {homeTargets.Count} full home streets{(fullHomeStreets > homeTargets.Count ? $" looked at of {fullHomeStreets}" : "")}; "
                    : $"{all.Count} households bid for a home on {homeBids.Count} of {homeTargets.Count} full home streets{(fullHomeStreets > homeTargets.Count ? $" looked at of {fullHomeStreets}" : "")}, {homeBids.Values.Max(v => v.Count)} on the one with most" +
                      (homes != null && homes.Weight > 1 ? $" (each seeker looked at stands for {homes.Weight:F1})" : "") + "; " +
                      $"bids from {all[0]:F2} to {all[all.Count - 1]:F2} times the rent there, middle {all[all.Count / 2]:F2}; ";
                if (all.Count > 0)
                {
                    // The street most households bid for, to follow from check to check.
                    var most = homeBids.OrderByDescending(kv => kv.Value.Count).First();
                    if (streets.TryGetValue(most.Key, out var favoured) && units.TryGetValue(most.Key, out var there))
                        homeBidsText += $"the street with most (segment {most.Key.Index}) has {there.Units[0]} homes, land value {favoured.Value:F1} after this check, its bids from {most.Value[most.Value.Count - 1]:F2} to {most.Value[0]:F2} times the rent; ";
                }
            }
            string businessText = "";
            if (businessTargets.Count > 0)
            {
                var all = businessBids == null ? new List<double>() : businessBids.Values.SelectMany(v => v).OrderBy(v => v).ToList();
                businessText = $"business premises: {businessTargets.Count} full streets of them{(fullBusinessStreets > businessTargets.Count ? $" looked at of {fullBusinessStreets}" : "")}, {businessUnits} units in all; " +
                    (all.Count == 0 ? "no company looking for premises bids for any; "
                                    : $"{businessBidders} companies looking for premises bid, on {businessBids!.Count} of them, from {all[0]:F2} to {all[all.Count - 1]:F2} times the rent there, each set against one unit; ");
            }
            // Beside the game's own value, for the log.
            double gameSum = 0, marketSum = 0; int n2 = 0;
            foreach (var s in streets)
            {
                if (!units.ContainsKey(s.Key)) continue;
                gameSum += GameReads.LandValueOf(em, s.Key); marketSum += s.Value.Value; n2++;
            }
            Mod.Log.Info($"market-land-value check {(apply ? "steps" : "shadow steps")}: {streets.Count} segments, {n2} with buildings; up {up}, down {down}, held {held}; " +
                         $"one more unit priced for {priced} uses that fill their street; {cleared} home streets stepped toward the rent their bidders would clear at; average pull on {weighed} streets with units {(weighed > 0 ? pullSum / weighed : 0):+0.00;-0.00;0.00}; seekers {recorder.Count}; " +
                         homeBidsText + businessText +
                         (homes != null ? $"homes valued by the game's score plus wellbeing from spare income: the typical home among {homes.Residents} residents looked at " +
                                          (homes.Typical.HasValue ? $"scores {homes.Typical.Value.Score:F0} and costs {homes.Typical.Value.Cost:F0} a day" : "is not known") +
                                          $"; the world outside is taken to offer happiness {homes.Valuation.OutsideHappiness:F0}" +
                                          (homes.ResidentsOnAverage.HasValue ? $", residents are at {homes.ResidentsOnAverage.Value.Happiness:F0} on average with homes worth {homes.ResidentsOnAverage.Value.Worth:F0} to them, so a household with no home bids until a home is worth {homes.Valuation.LeaveWorth(new HomeSeeker(), homes.ResidentsOnAverage) ?? 0:F0} to it" : "") +
                                          $"; of {homes.CanBid} seekers that can bid, {homes.HeldByOutside} are held by the world outside and the rest by another home here, middle happiness of seekers {homes.MiddleHappiness:F0}; " : "") +
                         $"average on built streets: market {(n2 > 0 ? marketSum / n2 : 0):F1}, game {(n2 > 0 ? gameSum / n2 : 0):F1}; " +
                         $"reasons {string.Join(", ", reasons.Select(r => r.Key + "=" + r.Value))}; {timer.Elapsed.TotalMilliseconds:F0} ms");
            foreach (var s in streets.Where(s => units.ContainsKey(s.Key)).OrderByDescending(s => units[s.Key].Total).Take(3))
            {
                var u = units[s.Key];
                Mod.Log.Info($"  segment {s.Key.Index}: homes {u.Occupied[0]}/{u.Units[0]}, shops {u.Occupied[1]}/{u.Units[1]}, industry {u.Occupied[2]}/{u.Units[2]}, offices {u.Occupied[3]}/{u.Units[3]} taken, building {u.Building}, empty days {s.Value.EmptyDays}; market {s.Value.Value:F1}, game {GameReads.LandValueOf(em, s.Key):F1}");
            }
        }
    }
}
