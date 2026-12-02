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
            public bool Build;
            public string Reason = "";
        }

        private EntityQuery definitions, edges;
        private SimulationSystem simulation = null!;
        private HousingProjection housing = null!;
        private BusinessSiteMarket business = null!;
        private readonly Dictionary<Entity, Judgement> cache = new Dictionary<Entity, Judgement>();
        private uint cacheFrame = uint.MaxValue;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            housing = World.GetOrCreateSystemManaged<HousingProjection>();
            business = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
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
            if (frame != cacheFrame) { cache.Clear(); cacheFrame = frame; }
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            double floor = FloorLandValue();
            HousingProjection.View? homes = null;
            BusinessSiteMarket.View? premises = null;
            var result = new List<Judgement>();
            foreach (var root in roots)
            {
                if (cache.TryGetValue(root, out var known)) { result.Add(known); continue; }
                if (result.Count >= limit) break;
                var d = em.GetComponentData<CreationDefinition>(root);
                var position = em.GetComponentData<ObjectDefinition>(root).m_Position;
                var prefab = d.m_Prefab;
                var property = em.GetComponentData<BuildingPropertyData>(prefab);
                var edge = GameReads.NearestEdge(em, edges, position, out float t);
                var j = new Judgement
                {
                    Definition = root, Prefab = prefab, Edge = edge, Position = position, Kind = KindOf(em, prefab),
                    FloorRent = GameReads.RentPerUnit(em, prefab, (float)floor, economy),
                };
                int homesHere = property.CountProperties(Game.Zones.AreaType.Residential);
                if (homesHere > 0)
                {
                    j.Units = homesHere;
                    homes ??= housing.Build(economy);
                    if (homes == null) { j.Reason = "score-inputs-not-ready"; j.Build = true; }
                    else if (homes.Seekers.Count == 0)
                    {
                        // Just after loading nothing has been recorded yet; with no evidence
                        // either way, the game decides.
                        j.Reason = "no-seekers-recorded-yet"; j.Build = true;
                    }
                    else
                    {
                        j.Bidders = homes.Seekers.Count;
                        j.FillPrice = housing.ProposalFillPrice(homes, prefab, new Building { m_RoadEdge = edge, m_CurvePosition = t }, j.FloorRent * 4);
                    }
                }
                else
                {
                    j.Units = 1;
                    premises ??= business.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
                    j.FillPrice = business.FillPrice(premises, property, position.x, position.z, Entity.Null, out j.Bidders);
                }
                if (j.Reason.Length == 0)
                {
                    var (build, margin, reason) = ConstructionGate.Decide(j.FillPrice, j.FloorRent);
                    j.Build = build; j.Margin = margin; j.Reason = reason;
                }
                cache[root] = j;
                result.Add(j);
            }
            return result;
        }

        public static string Describe(Judgement j) =>
            $"{j.Kind} prefab={GameReads.Id(j.Prefab)} units={j.Units} at ({j.Position.x:F0}, {j.Position.z:F0}) segment={j.Edge.Index}: " +
            $"fill price {(j.FillPrice.HasValue ? j.FillPrice.Value.ToString("F0") : "none")} vs floor rent {j.FloorRent:F0} " +
            $"({j.Bidders} {(j.Kind.StartsWith("residential") ? "recent home seekers" : "seeking companies")}) -> {j.Reason}";
    }
}
