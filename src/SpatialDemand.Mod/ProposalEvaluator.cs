using System;
using System.Collections.Generic;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Building = Game.Buildings.Building;

namespace SpatialDemand.Mod
{
    // Shared read-only service: judges a building the game has proposed, before it is
    // created, by "at what rent would this fill?". Homes use the move-in projection;
    // business premises use the companies currently seeking. The answer is compared with
    // the rent the building would charge on floor-value land. Judgements are remembered
    // for the frame, so two capabilities looking at the same proposals share the work.
    public partial class ProposalEvaluator : GameSystemBase
    {
        public sealed class Judgement
        {
            public Entity Definition, Prefab, Edge;
            public float3 Position;
            public string Kind = "";
            public int Units, Bidders;
            public double? FillPrice;
            public double FloorRent, Margin;
            // The rent the building has to fill at: the floor rent, or the street's rent
            // as it stands where tenants already on the street hold its value up.
            public double RentToCover;
            public bool HeldByOtherUse;
            // Market land value is not applied, so the game sets the rent on the street.
            public bool GameSetsRent;
            public bool Build, Repeat;
            public string Reason = "";
        }

        private EntityQuery definitions, edges;
        private SimulationSystem simulation = null!;
        private HousingProjection housing = null!;
        private BusinessSiteMarket business = null!;
        private SiteRecordsSystem siteRecords = null!;
        private uint sitesFrame = uint.MaxValue;
        private const uint RememberFrames = 2048;
        private readonly Dictionary<Entity, Judgement> cache = new Dictionary<Entity, Judgement>();
        private uint cacheFrame = uint.MaxValue;
        // The game re-proposes a rejected top-ranked lot every 16 frames; the same building
        // on the same lot is judged once and the answer reused for a while.
        private readonly Dictionary<(int, int, Entity), (uint frame, Judgement j)> recent = new Dictionary<(int, int, Entity), (uint, Judgement)>();
        public long Reused { get; private set; }
        // The two markets as last read, kept for a short while: reading them takes time
        // in proportion to the city, and proposals can come every 16 frames. A building
        // let through is added to the market of its kind as it was read, so that the
        // next proposal counts it as competition.
        private HousingProjection.View? homesView;
        private BusinessSiteMarket.View? premisesView;
        private uint homesViewFrame, premisesViewFrame;
        private const uint HomesViewFrames = 256, PremisesViewFrames = 64;
        // Road segments by map square, for finding the one nearest a proposal.
        private Dictionary<(int, int), List<int>>? edgeSquares;
        private Entity[] edgeEntities = System.Array.Empty<Entity>();
        private Colossal.Mathematics.Bezier4x3[] edgeCurves = System.Array.Empty<Colossal.Mathematics.Bezier4x3>();
        private uint edgeFrame;
        private const float EdgeSquare = 256f, EdgeReach = 120f;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            housing = World.GetOrCreateSystemManaged<HousingProjection>();
            business = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
            siteRecords = World.GetOrCreateSystemManaged<SiteRecordsSystem>();
            // The game's spawn definitions carry Deleted as a clean-up marker, so it is
            // required here rather than excluded.
            definitions = GetEntityQuery(ComponentType.ReadOnly<CreationDefinition>(), ComponentType.ReadOnly<ObjectDefinition>(),
                ComponentType.ReadOnly<Updated>(), ComponentType.ReadOnly<Deleted>());
            edges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<LandValue>(), ComponentType.ReadOnly<Curve>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            Enabled = false;
        }

        protected override void OnUpdate() { }

        // Judgements belong to the city they were made in.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            cache.Clear(); recent.Clear(); cacheFrame = uint.MaxValue; sitesFrame = uint.MaxValue;
            homesView = null; premisesView = null; edgeSquares = null;
        }

        private HousingProjection.View? HomesView(EconomyParameterData economy, uint frame)
        {
            if (homesView == null || unchecked(frame - homesViewFrame) >= HomesViewFrames)
            {
                long started = Timing.Start();
                // A different set of recorded seekers at each read, where there are more than are looked at.
                homesView = housing.Build(economy, frame / HomesViewFrames * 0.6180339887498949);
                homesViewFrame = frame;
                Timing.Stop(Timing.Part + "reading homes", started);
            }
            return homesView;
        }

        private BusinessSiteMarket.View PremisesView(EconomyParameterData economy, uint frame)
        {
            if (premisesView == null || unchecked(frame - premisesViewFrame) >= PremisesViewFrames)
            {
                long started = Timing.Start();
                premisesView = business.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
                premisesViewFrame = frame;
                Timing.Stop(Timing.Part + "reading premises", started);
            }
            return premisesView;
        }

        private void ReadEdges(uint frame)
        {
            using var entities = edges.ToEntityArray(Allocator.Temp);
            using var curves = edges.ToComponentDataArray<Curve>(Allocator.Temp);
            edgeEntities = entities.ToArray();
            edgeCurves = new Colossal.Mathematics.Bezier4x3[curves.Length];
            edgeSquares = new Dictionary<(int, int), List<int>>();
            for (int i = 0; i < curves.Length; i++)
            {
                var b = curves[i].m_Bezier;
                edgeCurves[i] = b;
                float minX = math.min(math.min(b.a.x, b.b.x), math.min(b.c.x, b.d.x)) - EdgeReach, maxX = math.max(math.max(b.a.x, b.b.x), math.max(b.c.x, b.d.x)) + EdgeReach;
                float minZ = math.min(math.min(b.a.z, b.b.z), math.min(b.c.z, b.d.z)) - EdgeReach, maxZ = math.max(math.max(b.a.z, b.b.z), math.max(b.c.z, b.d.z)) + EdgeReach;
                for (int x = (int)math.floor(minX / EdgeSquare); x <= (int)math.floor(maxX / EdgeSquare); x++)
                    for (int z = (int)math.floor(minZ / EdgeSquare); z <= (int)math.floor(maxZ / EdgeSquare); z++)
                    {
                        if (!edgeSquares.TryGetValue((x, z), out var list)) edgeSquares[(x, z)] = list = new List<int>();
                        list.Add(i);
                    }
            }
            edgeFrame = frame;
        }

        // The road segment nearest a point, with the curve position along it. The
        // segments are read every 512 frames, and again at once where none is found,
        // which is what a lot on a road just built looks like.
        private Entity NearestEdge(float3 position, uint frame, out float curvePosition)
        {
            var em = EntityManager;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (edgeSquares == null || unchecked(frame - edgeFrame) >= 512 || attempt == 1) ReadEdges(frame);
                curvePosition = 0;
                Entity best = Entity.Null;
                float bestDistance = EdgeReach;
                if (edgeSquares!.TryGetValue(((int)math.floor(position.x / EdgeSquare), (int)math.floor(position.z / EdgeSquare)), out var near))
                    foreach (int i in near)
                    {
                        float d = Colossal.Mathematics.MathUtils.Distance(edgeCurves[i].xz, position.xz, out float t);
                        if (d >= bestDistance || !em.Exists(edgeEntities[i]) || em.HasComponent<Deleted>(edgeEntities[i])) continue;
                        bestDistance = d; best = edgeEntities[i]; curvePosition = t;
                    }
                if (best != Entity.Null || edgeFrame == frame) return best;
            }
            curvePosition = 0;
            return Entity.Null;
        }

        private static readonly SiteUse[] Uses = { SiteUse.Residential, SiteUse.Commercial, SiteUse.Industrial, SiteUse.Office };

        // While market land value is applied a street's value is the balance of the pulls
        // of every unit on it. A new building that stood empty would pull it down only
        // by its share, so on a street that already has tenants it has to fill at the
        // street's rent as it stands; on an empty street the value can fall to meet it.
        private void RentToCover(Judgement j, EconomyParameterData economy, uint frame)
        {
            j.RentToCover = j.FloorRent;
            if (j.Edge == Entity.Null) return;
            if (World.GetExistingSystemManaged<MarketLandValueSystem>()?.Applied != true)
            {
                // Without market land value nothing brings a street's value down to meet
                // an empty building: it is charged the rent the game sets there.
                j.GameSetsRent = true;
                j.RentToCover = ConstructionGate.RentToCover(j.FloorRent,
                    GameReads.RentPerUnit(EntityManager, j.Prefab, GameReads.LandValueOf(EntityManager, j.Edge), economy), true);
                return;
            }
            // As often as the company records are read: less often in a large city.
            if (sitesFrame == uint.MaxValue || unchecked(frame - sitesFrame) >= business.Book.RefreshInterval) { siteRecords.Refresh(); sitesFrame = frame; }
            foreach (var use in Uses)
                if (siteRecords.Records.TryGetValue((j.Edge, use), out var there) && there.Occupied > 0)
                    j.HeldByOtherUse = true;
            if (j.HeldByOtherUse)
                j.RentToCover = ConstructionGate.RentToCover(j.FloorRent,
                    GameReads.RentPerUnit(EntityManager, j.Prefab, GameReads.LandValueOf(EntityManager, j.Edge), economy), true);
        }

        public bool AnyDefinitions => !definitions.IsEmptyIgnoreFilter;

        // Zoned buildings the game proposed this frame.
        public List<Entity> Projects()
        {
            var em = EntityManager;
            var roots = new List<Entity>();
            using var all = definitions.ToEntityArray(Allocator.Temp);
            foreach (var e in all)
            {
                var d = em.GetComponentData<CreationDefinition>(e);
                const CreationFlags required = CreationFlags.Permanent | CreationFlags.Construction;
                if ((d.m_Flags & required) == required && d.m_Original == Entity.Null && d.m_Owner == Entity.Null &&
                    !em.HasComponent<SignatureBuildingData>(d.m_Prefab) && em.HasComponent<SpawnableBuildingData>(d.m_Prefab) &&
                    em.HasComponent<BuildingPropertyData>(d.m_Prefab) && em.HasComponent<BuildingData>(d.m_Prefab))
                    roots.Add(e);
            }
            return roots;
        }

        public static string KindOf(EntityManager em, Entity prefab)
        {
            if (!em.HasComponent<SpawnableBuildingData>(prefab)) return "other";
            var zone = em.GetComponentData<SpawnableBuildingData>(prefab).m_ZonePrefab;
            if (!em.HasComponent<ZoneData>(zone)) return "other";
            var data = em.GetComponentData<ZoneData>(zone);
            var props = em.HasComponent<ZonePropertiesData>(zone) ? em.GetComponentData<ZonePropertiesData>(zone) : default;
            switch (data.m_AreaType)
            {
                case Game.Zones.AreaType.Residential:
                    var density = Game.Buildings.PropertyUtils.GetZoneDensity(data, props);
                    return density == ZoneDensity.Low ? "residential-low" : density == ZoneDensity.Medium ? "residential-medium" : "residential-high";
                case Game.Zones.AreaType.Commercial: return "commercial";
                case Game.Zones.AreaType.Industrial: return data.IsOffice() ? "office" : "industrial";
                default: return "other";
            }
        }

        public double FloorLandValue()
        {
            float setting = Mod.Settings?.FloorLandValue ?? 0;
            if (setting > 0) return setting;
            var q = GetEntityQuery(ComponentType.ReadOnly<LandValueParameterData>());
            return q.IsEmptyIgnoreFilter ? 0 : q.GetSingleton<LandValueParameterData>().m_LandValueBaseline;
        }

        // Call after completing jobs.
        public List<Judgement> Judge(List<Entity> roots, int limit)
        {
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            if (frame != cacheFrame)
            {
                cache.Clear(); cacheFrame = frame;
                if (recent.Count > 512)
                    foreach (var old in new List<(int, int, Entity)>(recent.Keys))
                        if (unchecked(frame - recent[old].frame) >= RememberFrames) recent.Remove(old);
            }
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            double floor = FloorLandValue();
            var result = new List<Judgement>();
            foreach (var root in roots)
            {
                if (cache.TryGetValue(root, out var known)) { result.Add(known); continue; }
                if (result.Count >= limit) break;
                var d = em.GetComponentData<CreationDefinition>(root);
                var position = em.GetComponentData<ObjectDefinition>(root).m_Position;
                var prefab = d.m_Prefab;
                var key = ((int)math.round(position.x), (int)math.round(position.z), prefab);
                if (recent.TryGetValue(key, out var seen) && unchecked(frame - seen.frame) < RememberFrames)
                {
                    var again = new Judgement
                    {
                        Definition = root, Prefab = prefab, Edge = seen.j.Edge, Position = position, Kind = seen.j.Kind, Units = seen.j.Units,
                        Bidders = seen.j.Bidders, FillPrice = seen.j.FillPrice, FloorRent = seen.j.FloorRent, Margin = seen.j.Margin,
                        RentToCover = seen.j.RentToCover, HeldByOtherUse = seen.j.HeldByOtherUse,
                        Build = seen.j.Build, Reason = seen.j.Reason, Repeat = true,
                    };
                    Reused++;
                    cache[root] = again;
                    result.Add(again);
                    continue;
                }
                var property = em.GetComponentData<BuildingPropertyData>(prefab);
                long streetStarted = Timing.Start();
                var edge = NearestEdge(position, frame, out float t);
                var j = new Judgement
                {
                    Definition = root, Prefab = prefab, Edge = edge, Position = position, Kind = KindOf(em, prefab),
                    FloorRent = GameReads.RentPerUnit(em, prefab, (float)floor, economy),
                };
                RentToCover(j, economy, frame);
                Timing.Stop(Timing.Part + "the street and its rent", streetStarted);
                var here = new Building { m_RoadEdge = edge, m_CurvePosition = t };
                var place = new BusinessBook.Place { X = position.x, Z = position.z, BuildingPrefab = prefab, Edge = edge, CurvePos = t };
                int homesHere = property.CountProperties(Game.Zones.AreaType.Residential);
                if (homesHere > 0)
                {
                    j.Units = homesHere;
                    var homes = HomesView(economy, frame);
                    if (homes == null) { j.Reason = "score-inputs-not-ready"; j.Build = true; }
                    else
                    {
                        // Judged on the seekers recorded so far, however few. Just after a
                        // load that is none, so nothing passes until households have been
                        // seen looking; letting everything through then built hundreds of
                        // homes nobody had bid for.
                        j.Bidders = homes.Seekers.Count;
                        long fillStarted = Timing.Start();
                        j.FillPrice = housing.ProposalFillPrice(homes, prefab, here, j.FloorRent * 4);
                        Timing.Stop(Timing.Part + "a home's fill price", fillStarted);
                    }
                }
                else
                {
                    j.Units = 1;
                    var premises = PremisesView(economy, frame);
                    // A business is judged by how its kind does in the city. Before the
                    // city has one company of the sector with a day's figures there is
                    // nothing to judge by, and the game decides.
                    if (!business.Book.HasProfile(j.Kind == "commercial")) { j.Reason = "no-company-of-this-kind-yet"; j.Build = true; }
                    else
                    {
                        long fillStarted = Timing.Start();
                        j.FillPrice = business.FillPrice(premises, place, property, Entity.Null, out j.Bidders);
                        Timing.Stop(Timing.Part + "premises' fill price", fillStarted);
                    }
                }
                if (j.Reason.Length == 0)
                {
                    var (build, margin, reason) = ConstructionGate.Decide(j.FillPrice, j.RentToCover);
                    if ((j.HeldByOtherUse || j.GameSetsRent) && reason == "fills-below-floor") reason = "fills-below-the-street's-rent";
                    j.Build = build; j.Margin = margin; j.Reason = reason;
                }
                if (j.Build)
                {
                    if (homesHere > 0) { if (homesView != null) housing.AddApproved(homesView, prefab, here, position.x, position.z); }
                    else if (premisesView != null) business.AddApproved(premisesView, place, property, economy);
                }
                cache[root] = j;
                recent[key] = (frame, j);
                result.Add(j);
            }
            return result;
        }

        public static string Describe(Judgement j) =>
            $"{j.Kind} prefab={GameReads.Id(j.Prefab)} units={j.Units} at ({j.Position.x:F0}, {j.Position.z:F0}) segment={j.Edge.Index}: " +
            $"fill price {(j.FillPrice.HasValue ? j.FillPrice.Value.ToString("F0") : "none")} vs " +
            (j.HeldByOtherUse ? $"rent {j.RentToCover:F0} on a street that has tenants (floor rent {j.FloorRent:F0}) "
             : j.GameSetsRent ? $"rent {j.RentToCover:F0} as the game sets it on the street (floor rent {j.FloorRent:F0}) " : $"floor rent {j.FloorRent:F0} ") +
            $"({j.Bidders} {(j.Kind.StartsWith("residential") ? "recent home seekers" : "companies seeking or types that could enter")}) -> {j.Reason}";
    }
}
