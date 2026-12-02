using Colossal.Mathematics;
using Game.Buildings;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using AreaType = Game.Zones.AreaType;

namespace SpatialDemand.Mod
{
    // Small read-only helpers shared by services and capabilities. Nothing here writes.
    internal static class GameReads
    {
        public const int FramesPerDay = 262144;

        public static long Id(Entity e) => ((long)e.Version << 32) | (uint)e.Index;

        // The game's own asking-rent formula for one unit of a building prefab on land of
        // the given value, as the rent adjustment system computes it.
        public static double RentPerUnit(EntityManager em, Entity prefab, float landValue, EconomyParameterData economy)
        {
            if (!em.HasComponent<BuildingPropertyData>(prefab) || !em.HasComponent<BuildingData>(prefab)) return 0;
            var property = em.GetComponentData<BuildingPropertyData>(prefab);
            var lot = em.GetComponentData<BuildingData>(prefab).m_LotSize;
            var area = AreaType.None;
            int level = 1;
            bool ignoreLandValue = false;
            if (em.HasComponent<SpawnableBuildingData>(prefab))
            {
                var spawnable = em.GetComponentData<SpawnableBuildingData>(prefab);
                level = spawnable.m_Level;
                if (em.HasComponent<ZoneData>(spawnable.m_ZonePrefab))
                    area = em.GetComponentData<ZoneData>(spawnable.m_ZonePrefab).m_AreaType;
                if (em.HasComponent<ZonePropertiesData>(spawnable.m_ZonePrefab))
                    ignoreLandValue = em.GetComponentData<ZonePropertiesData>(spawnable.m_ZonePrefab).m_IgnoreLandValue;
            }
            return PropertyUtils.GetRentPricePerRenter(property, level, lot.x * lot.y, landValue, area, ref economy, ignoreLandValue);
        }

        public static AreaType Area(EntityManager em, Entity prefab)
        {
            if (!em.HasComponent<SpawnableBuildingData>(prefab)) return AreaType.None;
            var zone = em.GetComponentData<SpawnableBuildingData>(prefab).m_ZonePrefab;
            return em.HasComponent<ZoneData>(zone) ? em.GetComponentData<ZoneData>(zone).m_AreaType : AreaType.None;
        }

        public static float LandValueOf(EntityManager em, Entity edge) =>
            edge != Entity.Null && em.HasComponent<LandValue>(edge) ? em.GetComponentData<LandValue>(edge).m_LandValue : 0f;

        // The road segment nearest a point, with the curve position along it.
        public static Entity NearestEdge(EntityManager em, EntityQuery edges, float3 position, out float curvePosition, float maxDistance = 120f)
        {
            curvePosition = 0;
            Entity best = Entity.Null;
            float bestDistance = maxDistance;
            using var entities = edges.ToEntityArray(Allocator.Temp);
            using var curves = edges.ToComponentDataArray<Curve>(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                float d = MathUtils.Distance(curves[i].m_Bezier.xz, position.xz, out float t);
                if (d < bestDistance) { bestDistance = d; best = entities[i]; curvePosition = t; }
            }
            return best;
        }
    }
}
