using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game;
using Game.Agents;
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
        private CommuteTable commute = null!;
        private EntityQuery homeless;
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
            commute = World.GetOrCreateSystemManaged<CommuteTable>();
            // Households of the city with no home yet: looking for one.
            homeless = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<HouseholdCitizen>() },
                None = new[]
                {
                    ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<TouristHousehold>(), ComponentType.ReadOnly<CommuterHousehold>(),
                    ComponentType.ReadOnly<MovingAway>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                },
            });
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
            check = null;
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
            if (check == null && unchecked(frame - lastDaily) >= interval)
            {
                lastDaily = frame;
                StartCheck(apply, frame);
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
            public readonly List<Entity> Residents = new List<Entity>();
            public int Building;
            public int Total => Units[0] + Units[1] + Units[2] + Units[3];
        }

        // Streets with every unit taken are what companies bid for. A large city has
        // thousands; each check looks at this many of them, a different set each time,
        // so that the check does not hold the game up. A street not looked at gets no
        // bid at that check and holds.
        private const int MaxBusinessTargets = 400;
        // Homes are priced by an auction among the city's households: about this many of
        // the residents, at least one from every street with any, each standing for an
        // equal share of its own street's residents, so that every street starts as full
        // as it is; and up to this many households with no home, standing for them all.
        // Each weighs this many of the home streets worth most to it at the rents now,
        // and its own.
        private const int MaxResidents = 3000, MaxHomeless = 300, PlacesEach = 24, MaxRounds = 40;
        // The households are read for the auction over as many updates as it takes,
        // this long in each.
        private const double ChooserMilliseconds = 6;
        private uint checks;

        private static List<T> Thin<T>(List<T> all, int most, uint turn)
        {
            if (all.Count <= most) return all;
            var kept = new List<T>(most);
            double step = all.Count / (double)most, offset = turn % 89 / 89.0 * step;
            for (int i = 0; i < most; i++) kept.Add(all[(int)(offset + i * step) % all.Count]);
            return kept;
        }

        // A check is spread over many updates, the way the game spreads its own work:
        // the buildings are read a sixteenth at a time, then the home streets, then the
        // households a few milliseconds' worth at a time, the auction runs a round an
        // update, and the streets step a sixteenth at a time. No one update does the
        // whole check.
        private const int Slices = 16;
        private sealed class Check
        {
            public uint Frame;
            public bool Apply;
            public int Stage, Slice;
            public LandValueRules Rules = new LandValueRules();
            public EconomyParameterData Economy;
            public Entity[] Buildings = Array.Empty<Entity>();
            public readonly Dictionary<Entity, OnStreet> Units = new Dictionary<Entity, OnStreet>();
            // The home streets, as places in the auction: one home like those there, its
            // rent now, bills and quality, and the homes on the street.
            public List<HousingProjection.StreetTarget> HomeStreets = new List<HousingProjection.StreetTarget>();
            public readonly List<HousingProjection.StreetTarget> Places = new List<HousingProjection.StreetTarget>();
            public readonly List<double> StartRents = new List<double>(), Bills = new List<double>(), Homes = new List<double>();
            public readonly List<HomeScoreAdapter.OptionQuality> Qualities = new List<HomeScoreAdapter.OptionQuality>();
            public readonly Dictionary<Entity, int> PlaceOf = new Dictionary<Entity, int>();
            // Homes held by households that do not choose in the auction: supported ones,
            // and ones whose commute is not known yet.
            public double[] HeldHomes = Array.Empty<double>();
            // The households sampled, how many the city has, and each one's share.
            public readonly List<(Entity household, double weight)> Sampled = new List<(Entity, double)>();
            public int AllHouseholds, NextHousehold;
            public HousingProjection.View? FirstHomes;
            public HomeValuation Valuation = new HomeValuation();
            public double ValueShare = 0.5;
            public readonly List<HomeChooser> Choosers = new List<HomeChooser>();
            public HomeChooser Scratch = new HomeChooser();
            public readonly Dictionary<(int, int, int), double[]> ScoreRows = new Dictionary<(int, int, int), double[]>();
            public readonly Dictionary<CommuteTable.Row, double[]> RowUnits = new Dictionary<CommuteTable.Row, double[]>();
            public int Waiting, Supported, Homeless, Workers, Unplaced, Leaving;
            public HomeAuction.Market? Auction;
            public List<BusinessSiteMarket.StreetTarget> BusinessTargets = new List<BusinessSiteMarket.StreetTarget>();
            public int FullBusinessStreets, BusinessUnits, BusinessBidders;
            public Dictionary<(Entity, int), List<double>>? BusinessBids;
            public Dictionary<Entity, BusinessBook.CompanyRecord>? Books;
            public Entity[] StreetKeys = Array.Empty<Entity>();
            public int Up, Down, Held, Priced, Weighed, Cleared;
            public double PullSum;
            public readonly Dictionary<string, int> Reasons = new Dictionary<string, int>();
            public readonly List<double> ClearingRatios = new List<double>();
            public double Milliseconds, Longest;
            public int Updates;
        }
        private Check? check;

        private void StartCheck(bool apply, uint frame)
        {
            checks++;
            check = new Check
            {
                Frame = frame, Apply = apply,
                Economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>(),
                Rules = new LandValueRules
                {
                    StepFraction = (Mod.Settings?.LandValueStepPercent ?? 5) / 100.0,
                    Max = Mod.Settings?.LandValueMax ?? 10000,
                    EmptyDaysBeforeStepDown = 2,
                },
            };
            using var list = buildings.ToEntityArray(Allocator.Temp);
            check.Buildings = list.ToArray();
        }

        // One update's share of the check under way, if any. Called by the stepper.
        internal void ContinueCheck()
        {
            var c = check;
            if (c == null) return;
            if (Mode == CapabilityMode.Off) { check = null; return; }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            long started = Timing.Start();
            EntityManager.CompleteAllTrackedJobs();
            string part;
            switch (c.Stage)
            {
                case 0: part = "reading buildings"; ReadBuildings(c); break;
                case 1: part = "full streets and business bids"; FindTargets(c); break;
                case 2: part = "home streets"; ReadHomeStreets(c); break;
                case 3: part = "households"; ReadChoosers(c); break;
                case 4: part = "home auction"; AuctionRound(c); break;
                case 5: part = "stepping streets"; StepStreets(c); break;
                default: part = "report"; Report(c); check = null; break;
            }
            double ms = timer.Elapsed.TotalMilliseconds;
            c.Milliseconds += ms; c.Updates++;
            if (ms > c.Longest) c.Longest = ms;
            Timing.Stop(Timing.LandValue + part, started);
        }

        // Moves to the next slice, or to the next stage after the last one.
        private static bool NextSlice(Check c)
        {
            if (++c.Slice < Slices) return false;
            c.Slice = 0; c.Stage++;
            return true;
        }

        private static (int from, int to) Range(int count, int slice) => (count * slice / Slices, count * (slice + 1) / Slices);

        // What stands on each street: every building with its use, and by use the units,
        // the tenants and one building to stand for it.
        private void ReadBuildings(Check c)
        {
            var em = EntityManager;
            var (from, to) = Range(c.Buildings.Length, c.Slice);
            for (int i = from; i < to; i++)
            {
                var b = c.Buildings[i];
                if (!em.Exists(b) || em.HasComponent<Deleted>(b) || !em.HasComponent<Building>(b) || !em.HasBuffer<Renter>(b)) continue;
                var edge = em.GetComponentData<Building>(b).m_RoadEdge;
                if (edge == Entity.Null) continue;
                var prefab = em.GetComponentData<PrefabRef>(b).m_Prefab;
                bool uc = em.HasComponent<UnderConstruction>(b);
                if (uc) { var next = em.GetComponentData<UnderConstruction>(b).m_NewPrefab; if (next != Entity.Null) prefab = next; }
                if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                int n = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties();
                int taken = uc ? 0 : em.GetBuffer<Renter>(b, true).Length;
                if (!c.Units.TryGetValue(edge, out var u)) c.Units[edge] = u = new OnStreet();
                if (uc) { u.Building += n; continue; }
                // A building with homes counts as homes, whatever else is in it.
                int use = em.HasComponent<ResidentialProperty>(b) ? 0 : em.HasComponent<CommercialProperty>(b) ? 1 : em.HasComponent<OfficeProperty>(b) ? 3 : 2;
                u.Units[use] += n; u.Occupied[use] += Math.Min(n, taken);
                if (use == 0)
                    foreach (var r in em.GetBuffer<Renter>(b, true))
                        if (em.HasComponent<Household>(r.m_Renter)) u.Residents.Add(r.m_Renter);
                if (u.Like[use] == Entity.Null) u.Like[use] = b;
                u.Buildings.Add((b, prefab, use, n));
            }
            if (NextSlice(c)) c.Buildings = Array.Empty<Entity>();
        }

        private static bool Standing(EntityManager em, Entity b) =>
            b != Entity.Null && em.Exists(b) && !em.HasComponent<Deleted>(b) && em.HasComponent<PrefabRef>(b) && em.HasComponent<Building>(b);

        // The home streets for the auction, the households to take part, and the bids of
        // companies looking for premises, which are few and are worked out in one go.
        private void FindTargets(Check c)
        {
            var em = EntityManager;
            var economy = c.Economy;
            foreach (var entry in streets)
            {
                if (!c.Units.TryGetValue(entry.Key, out var on) || on.Units[0] <= 0) continue;
                var like = on.Like[0];
                if (!Standing(em, like)) continue;
                c.HomeStreets.Add(new HousingProjection.StreetTarget
                {
                    Street = entry.Key, Like = like,
                    Rent = Math.Max(1, GameReads.RentPerUnit(em, em.GetComponentData<PrefabRef>(like).m_Prefab, (float)entry.Value.Value, economy)),
                });
            }
            // The households in the auction: an even share of each street's residents,
            // starting at a different one each check, and of the households with no home.
            double turn = checks * 0.6180339887498949 % 1.0;
            void Sample(List<Entity> from, int most)
            {
                int n = Math.Min(from.Count, Math.Max(1, most));
                if (n == 0) return;
                double step = from.Count / (double)n;
                for (int i = 0; i < n; i++) c.Sampled.Add((from[Math.Min(from.Count - 1, (int)((turn + i) * step))], from.Count / (double)n));
            }
            int residents = 0;
            foreach (var t in c.HomeStreets) residents += c.Units[t.Street].Residents.Count;
            double share = Math.Min(1.0, MaxResidents / (double)Math.Max(1, residents));
            foreach (var t in c.HomeStreets)
            {
                var living = c.Units[t.Street].Residents;
                Sample(living, (int)Math.Round(living.Count * share));
            }
            using (var none = homeless.ToEntityArray(Allocator.Temp))
            {
                var list = new List<Entity>(none.Length);
                foreach (var h in none) list.Add(h);
                Sample(list, MaxHomeless);
                c.AllHouseholds = residents + list.Count;
            }
            // Business premises: each company looking for premises bids for one full
            // street at most, and types that are not looking do not bid.
            foreach (var entry in streets)
            {
                if (!c.Units.TryGetValue(entry.Key, out var on) || on.Building > 0) continue;
                for (int use = 1; use < 4; use++)
                {
                    if (on.Units[use] <= 0 || on.Occupied[use] < on.Units[use]) continue;
                    var like = on.Like[use];
                    if (!Standing(em, like) || !em.HasComponent<Game.Objects.Transform>(like)) continue;
                    var likePrefab = em.GetComponentData<PrefabRef>(like).m_Prefab;
                    if (!em.HasComponent<BuildingPropertyData>(likePrefab)) continue;
                    var pos = em.GetComponentData<Game.Objects.Transform>(like).m_Position;
                    c.BusinessTargets.Add(new BusinessSiteMarket.StreetTarget
                    {
                        Street = entry.Key, Use = use,
                        Place = new BusinessBook.Place { X = pos.x, Z = pos.z, BuildingPrefab = likePrefab, Edge = entry.Key, CurvePos = em.GetComponentData<Building>(like).m_CurvePosition },
                        Property = em.GetComponentData<BuildingPropertyData>(likePrefab),
                        Rent = Math.Max(1, GameReads.RentPerUnit(em, likePrefab, (float)entry.Value.Value, economy)),
                    });
                    c.BusinessUnits += on.Units[use];
                }
            }
            c.FullBusinessStreets = c.BusinessTargets.Count;
            c.BusinessTargets = Thin(c.BusinessTargets, MaxBusinessTargets, checks);
            c.Priced += c.BusinessTargets.Count;
            var premises = business.Build(c.Frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
            if (c.BusinessTargets.Count > 0) c.BusinessBids = business.StreetBids(premises, c.BusinessTargets, out c.BusinessBidders);
            // What each company has left before rent, where its accounts are read.
            c.Books = new Dictionary<Entity, BusinessBook.CompanyRecord>();
            foreach (var r in business.Book.Records) if (r.HasLedger) c.Books[r.Entity] = r;
            c.Stage++;
        }

        // The home streets as places to choose: a home like those there, what it costs
        // besides rent, and its quality, a sixteenth of the streets at a time.
        private void ReadHomeStreets(Check c)
        {
            var (from, to) = Range(c.HomeStreets.Count, c.Slice);
            var prepared = housing.Prepare(c.HomeStreets.GetRange(from, to - from), c.Economy);
            // The game's score inputs are not ready: again at the next update.
            if (prepared == null) return;
            for (int i = 0; i < prepared.Streets.Count; i++)
            {
                var t = prepared.Streets[i];
                c.PlaceOf[t.Street] = c.Places.Count;
                c.Places.Add(t);
                c.StartRents.Add(t.Rent);
                c.Bills.Add(prepared.Targets[i].Bills);
                c.Homes.Add(c.Units[t.Street].Units[0]);
                c.Qualities.Add(prepared.Qualities[i]);
            }
            if (NextSlice(c))
            {
                c.HeldHomes = new double[c.Places.Count];
                int n = c.Places.Count;
                c.Scratch = new HomeChooser
                {
                    Places = Enumerable.Range(0, n).ToArray(), Scores = new double[n], Bills = c.Bills.ToArray(), Commutes = new double[n],
                };
            }
        }

        // The game's home score of every place for a household of this make-up.
        private static double[] ScoreRow(Check c, int size, int children, int happiness)
        {
            var key = (size, children, happiness);
            if (c.ScoreRows.TryGetValue(key, out var row)) return row;
            row = new double[c.Places.Count];
            for (int t = 0; t < row.Length; t++) row[t] = HomeScoreAdapter.Score(c.Qualities[t], size, children, happiness);
            c.ScoreRows[key] = row;
            return row;
        }

        // The time to work from every place, for one workplace's row.
        private static double[] Units(Check c, CommuteTable.Row row)
        {
            if (c.RowUnits.TryGetValue(row, out var units)) return units;
            units = new double[c.Places.Count];
            for (int t = 0; t < units.Length; t++) units[t] = row.Units(c.Places[t].Street);
            c.RowUnits[row] = units;
            return units;
        }

        // The sampled households, a few milliseconds' worth at a time: each with what every
        // place is worth to it apart from rent (the game's score, the bills, getting to work
        // from there as money), the place it lives in, and what leaving would be worth.
        private void ReadChoosers(Check c)
        {
            var em = EntityManager;
            var economy = c.Economy;
            if (c.FirstHomes == null)
            {
                // The valuation, and the residents' happiness for households with no home.
                c.FirstHomes = housing.Build(economy, 0);
                if (c.FirstHomes == null) return;
                c.Valuation = c.FirstHomes.Valuation;
                c.ValueShare = Mod.Settings?.CommuteValueShare ?? 0.5;
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var workers = GetComponentLookup<Worker>(true);
            var citizens = GetComponentLookup<Citizen>(true);
            var health = GetComponentLookup<HealthProblem>(true);
            var students = GetComponentLookup<Game.Citizens.Student>(true);
            var owned = GetBufferLookup<Game.Vehicles.OwnedVehicle>(true);
            var cars = GetComponentLookup<Game.Vehicles.PersonalCar>(true);
            var rates = taxes.GetTaxRates();
            var sc = c.Scratch;
            int places = c.Places.Count;
            while (c.NextHousehold < c.Sampled.Count && timer.Elapsed.TotalMilliseconds < ChooserMilliseconds)
            {
                var (household, weight) = c.Sampled[c.NextHousehold++];
                if (!em.Exists(household) || !em.HasBuffer<HouseholdCitizen>(household) || em.HasComponent<MovingAway>(household)) continue;
                var members = em.GetBuffer<HouseholdCitizen>(household, true);
                if (members.Length == 0) continue;
                int place = -1, rentNow = 0;
                if (em.HasComponent<PropertyRenter>(household))
                {
                    var renting = em.GetComponentData<PropertyRenter>(household);
                    var home = renting.m_Property;
                    if (home != Entity.Null && em.HasComponent<ResidentialProperty>(home) && em.HasComponent<Building>(home))
                    {
                        // A home on a street that is not among the places is left out.
                        if (!c.PlaceOf.TryGetValue(em.GetComponentData<Building>(home).m_RoadEdge, out place)) { c.Unplaced++; continue; }
                        rentNow = renting.m_Rent;
                    }
                }
                if (place < 0) c.Homeless++;
                // A household the game supports pays with money it does not have: it keeps
                // its home and takes no part.
                if (CitizenUtils.IsHouseholdNeedSupport(members, ref citizens, ref students)) { if (place >= 0) c.HeldHomes[place] += weight; c.Supported++; continue; }
                var commuters = commute.Commuters(members, economy);
                bool car = CitizenUtils.HouseholdHasCar(household, owned, cars);
                var rows = Array.Empty<CommuteTable.Row>();
                // One whose commute is not known yet keeps its home this time.
                if (commuters.Count > 0 && !commute.TryRows(commuters, car, out rows)) { if (place >= 0) c.HeldHomes[place] += weight; c.Waiting++; continue; }
                c.Workers += commuters.Count;
                int children = 0, happy = 0;
                for (int i = 0; i < members.Length; i++)
                {
                    if (!citizens.HasComponent(members[i].m_Citizen)) continue;
                    var citizen = citizens[members[i].m_Citizen];
                    happy += citizen.Happiness;
                    if (citizen.GetAge() == CitizenAge.Child) children++;
                }
                int happiness = happy / members.Length;
                var scores = ScoreRow(c, members.Length, children, happiness);
                Array.Copy(scores, sc.Scores, places);
                Array.Clear(sc.Commutes, 0, places);
                for (int w = 0; w < commuters.Count; w++)
                {
                    var units = Units(c, rows[w]);
                    double pay = commuters[w].HourlyPay;
                    for (int t = 0; t < places; t++) sc.Commutes[t] += HomeCommute.Trip(units[t], pay, c.ValueShare);
                }
                var seeker = new HomeSeeker
                {
                    Income = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates),
                    Size = members.Length, Happiness = happiness,
                    CurrentScore = place >= 0 ? scores[place] : double.NegativeInfinity,
                    CurrentCost = place >= 0 ? rentNow + c.Bills[place] : 0,
                    CurrentCommute = place >= 0 ? sc.Commutes[place] : 0,
                };
                sc.Seeker = seeker; sc.Weight = weight; sc.Current = place;
                sc.Outside = c.Valuation.LeaveWorth(seeker, c.FirstHomes.ResidentsOnAverage);
                c.Choosers.Add(HomeAuction.Kept(c.Valuation, sc, c.StartRents, PlacesEach));
            }
            if (c.NextHousehold >= c.Sampled.Count) { c.Stage++; c.Slice = 0; }
        }

        // One round of the auction an update; the streets step once it is over.
        private void AuctionRound(Check c)
        {
            if (c.Auction == null)
            {
                var capacity = new double[c.Places.Count];
                for (int t = 0; t < capacity.Length; t++) capacity[t] = Math.Max(0, c.Homes[t] - c.HeldHomes[t]);
                c.Auction = new HomeAuction.Market(c.Valuation, c.Choosers, c.StartRents, capacity, MaxRounds);
            }
            c.Auction.Round();
            if (!c.Auction.Done) return;
            foreach (int k in c.Auction.Result.Choices) if (k < 0) c.Leaving++;
            c.StreetKeys = streets.Keys.ToArray();
            costs.Refresh(simulation.frameIndex);
            c.Stage++; c.Slice = 0;
        }

        private void StepStreets(Check c)
        {
            var em = EntityManager;
            var rules = c.Rules;
            var economy = c.Economy;
            var workers = GetComponentLookup<Worker>(true);
            var citizens = GetComponentLookup<Citizen>(true);
            var health = GetComponentLookup<HealthProblem>(true);
            var students = GetComponentLookup<Game.Citizens.Student>(true);
            var rates = taxes.GetTaxRates();
            var nextBusinessBid = new int[4];
            var (from, to) = Range(c.StreetKeys.Length, c.Slice);
            for (int k = from; k < to; k++)
            {
                var key = c.StreetKeys[k];
                if (!streets.TryGetValue(key, out var street)) continue;
                c.Units.TryGetValue(key, out var u);
                // Where the auction took this street's homes above the rent now, by how much:
                // every home there pulls up by that, as one more household would pay it.
                double? homeRatio = null;
                int place = -1;
                if (c.Auction != null && c.PlaceOf.TryGetValue(key, out place) && c.Auction.Result.Rents[place] > c.StartRents[place] * (1 + 1e-4))
                    homeRatio = c.Auction.Result.Rents[place] / c.StartRents[place];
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
                    // Every unit pulls on the street, weighted by the rent it stands for.
                    foreach (var (building, prefab, use, n) in u.Buildings)
                    {
                        if (!em.Exists(building) || !em.HasBuffer<Renter>(building)) continue;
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
                                if (use == 0 && homeRatio.HasValue) bid = homeRatio.Value * rent;
                            }
                            else if (em.HasComponent<CompanyData>(renter))
                            {
                                if (c.Books != null && c.Books.TryGetValue(renter, out var record)) canPay = record.Ledger.Gross;
                                // The bids for premises of this use on this street, highest first,
                                // each set against one unit. A shop inside a building of homes has
                                // no bid worked out.
                                if (use != 0 && c.BusinessBids != null && c.BusinessBids.TryGetValue((key, use), out var forUse) && nextBusinessBid[use] < forUse.Count)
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
                // A home street the auction priced above its rent now goes toward that rent:
                // the rent at which no more households want its homes than it has.
                if (u != null && homeRatio.HasValue && Standing(em, c.Places[place].Like))
                {
                    var target = c.Places[place];
                    c.ClearingRatios.Add(homeRatio.Value);
                    var prefab = em.GetComponentData<PrefabRef>(target.Like).m_Prefab;
                    double atZero = GameReads.RentPerUnit(em, prefab, 0, economy);
                    double perValue = (GameReads.RentPerUnit(em, prefab, 1000, economy) - atZero) / 1000;
                    double next = MarketLandValue.TowardClearing(Math.Min(rules.Max, Math.Max(rules.Min, street.Value)), c.StartRents[place], homeRatio.Value * c.StartRents[place], atZero, perValue, rules.Max);
                    if (next > value) { value = next; step = LandValueStep.Up; reason = "toward-auction-rent"; c.Cleared++; }
                }
                if (weight > 0) { c.PullSum += weighted / weight; c.Weighed++; }
                c.Reasons.TryGetValue(reason, out int count); c.Reasons[reason] = count + 1;
                if (step == LandValueStep.Up) c.Up++; else if (step == LandValueStep.Down) c.Down++; else c.Held++;
                street.Value = value;
                street.LastStep = c.Frame;
                street.Last = step;
                street.HasUnits = u != null && u.Total > 0;
                if (c.Apply && em.Exists(key) && em.HasComponent<LandValue>(key))
                {
                    var lv = em.GetComponentData<LandValue>(key);
                    if (Math.Abs(lv.m_LandValue - value) > 0.01) { lv.m_LandValue = (float)value; em.SetComponentData(key, lv); }
                }
            }
            NextSlice(c);
        }

        private void Report(Check c)
        {
            var em = EntityManager;
            var units = c.Units;
            string homeBidsText = "";
            if (c.Places.Count > 0)
            {
                var result = c.Auction?.Result;
                var ratios = c.ClearingRatios.OrderBy(v => v).ToList();
                homeBidsText = $"home auction over {c.Places.Count} home streets: {c.Choosers.Count} households chose, standing for {c.Choosers.Sum(h => h.Weight):F0} of {c.AllHouseholds} " +
                    $"({c.Homeless} with no home), {c.Workers} workers among them; held their homes without choosing: {c.Supported} supported, {c.Waiting} waiting for commute times " +
                    $"(commute rows {commute.Rows} for {commute.HomeStreets} home streets, {commute.Waited} of {commute.Asked} asks waited)" +
                    (c.Unplaced > 0 ? $", {c.Unplaced} on streets not priced" : "") + "; " +
                    (result == null ? "the auction did not run; "
                        : $"{result.OverAtStart} streets wanted by more households than they have homes at the rents now, {(result.Settled ? "settled" : "not settled")} after {result.Rounds} rounds; " +
                          $"{c.Leaving} households would rather leave the city; ") +
                    (ratios.Count == 0 ? "no street went above its rent; "
                                       : $"{ratios.Count} streets went above their rent, from {ratios[0]:F2} to {ratios[ratios.Count - 1]:F2} times it, middle {ratios[ratios.Count / 2]:F2}; ");
                if (result != null && ratios.Count > 0)
                {
                    int top = 0;
                    for (int t = 1; t < c.Places.Count; t++)
                        if (result.Rents[t] / c.StartRents[t] > result.Rents[top] / c.StartRents[top]) top = t;
                    var street = c.Places[top].Street;
                    homeBidsText += $"the street raised most (segment {street.Index}) has {c.Homes[top]:F0} homes, rent {c.StartRents[top]:F0} -> {result.Rents[top]:F0}, " +
                                    $"{result.Demand[top]:F1} households wanting it at the end, land value {(streets.TryGetValue(street, out var raised) ? raised.Value : 0):F1} after this check; ";
                }
            }
            string businessText = "";
            if (c.BusinessTargets.Count > 0)
            {
                var all = c.BusinessBids == null ? new List<double>() : c.BusinessBids.Values.SelectMany(v => v).OrderBy(v => v).ToList();
                businessText = $"business premises: {c.BusinessTargets.Count} full streets of them{(c.FullBusinessStreets > c.BusinessTargets.Count ? $" looked at of {c.FullBusinessStreets}" : "")}, {c.BusinessUnits} units in all; " +
                    (all.Count == 0 ? "no company looking for premises bids for any; "
                                    : $"{c.BusinessBidders} companies looking for premises bid, on {c.BusinessBids!.Count} of them, from {all[0]:F2} to {all[all.Count - 1]:F2} times the rent there, each set against one unit; ");
            }
            var homes = c.FirstHomes;
            // Beside the game's own value, for the log.
            double gameSum = 0, marketSum = 0; int n2 = 0;
            foreach (var s in streets)
            {
                if (!units.ContainsKey(s.Key) || !em.Exists(s.Key)) continue;
                gameSum += GameReads.LandValueOf(em, s.Key); marketSum += s.Value.Value; n2++;
            }
            Mod.Log.Info($"market-land-value check {(c.Apply ? "steps" : "shadow steps")}: {streets.Count} segments, {n2} with buildings; up {c.Up}, down {c.Down}, held {c.Held}; " +
                         $"one more unit priced for {c.Priced} uses that fill their street; {c.Cleared} home streets stepped toward the auction's rent; average pull on {c.Weighed} streets with units {(c.Weighed > 0 ? c.PullSum / c.Weighed : 0):+0.00;-0.00;0.00}; seekers {recorder.Count}; " +
                         homeBidsText + businessText +
                         (homes != null ? $"homes valued by the game's score plus wellbeing from what income leaves after the home and the commute: the typical home among {homes.Residents} residents looked at " +
                                          (homes.Typical.HasValue ? $"scores {homes.Typical.Value.Score:F0} and costs {homes.Typical.Value.Cost:F0} a day" : "is not known") +
                                          $"; the world outside is taken to offer happiness {homes.Valuation.OutsideHappiness:F0}" +
                                          (homes.ResidentsOnAverage.HasValue ? $", residents are at {homes.ResidentsOnAverage.Value.Happiness:F0} on average with homes worth {homes.ResidentsOnAverage.Value.Worth:F0} to them, so a household with no home takes a home only if it is worth {homes.Valuation.LeaveWorth(new HomeSeeker(), homes.ResidentsOnAverage) ?? 0:F0} to it" : "") + "; " : "") +
                         $"average on built streets: market {(n2 > 0 ? marketSum / n2 : 0):F1}, game {(n2 > 0 ? gameSum / n2 : 0):F1}; " +
                         $"reasons {string.Join(", ", c.Reasons.Select(r => r.Key + "=" + r.Value))}; " +
                         $"{c.Milliseconds:F0} ms over {c.Updates + 1} updates and {unchecked(simulation.frameIndex - c.Frame)} frames, the longest {c.Longest:F1} ms");
            foreach (var s in streets.Where(s => units.ContainsKey(s.Key) && em.Exists(s.Key)).OrderByDescending(s => units[s.Key].Total).Take(3))
            {
                var u = units[s.Key];
                Mod.Log.Info($"  segment {s.Key.Index}: homes {u.Occupied[0]}/{u.Units[0]}, shops {u.Occupied[1]}/{u.Units[1]}, industry {u.Occupied[2]}/{u.Units[2]}, offices {u.Occupied[3]}/{u.Units[3]} taken, building {u.Building}, empty days {s.Value.EmptyDays}; market {s.Value.Value:F1}, game {GameReads.LandValueOf(em, s.Key):F1}");
            }
        }
    }

    // Moves the market land value check along a little at a time, every 16 frames.
    public partial class MarketLandValueStepper : GameSystemBase
    {
        private MarketLandValueSystem capability = null!;
        private bool stopped;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;
        protected override void OnCreate()
        {
            base.OnCreate();
            capability = World.GetOrCreateSystemManaged<MarketLandValueSystem>();
        }
        protected override void OnUpdate()
        {
            if (stopped) return;
            long started = Timing.Start();
            try { capability.ContinueCheck(); }
            catch (Exception error)
            {
                // Like a fault in a capability: stop for the session and say so once.
                stopped = true;
                Mod.Log.Error(error, "market-land-value stopped its checks for this session; streets keep the values they have");
            }
            finally { Timing.Stop("market-land-value check", started); }
        }
    }
}
