using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Transform = Game.Objects.Transform;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Shared read-only service: one site record per street segment and use, built from
    // what stands on that segment. It is not scheduled and never writes to the game;
    // capabilities call Refresh when they need fresh records.
    public partial class SiteRecordsSystem : GameSystemBase
    {
        public struct Counts
        {
            public int Buildings, UnderConstructionSkipped, NoRoad;
        }

        private EntityQuery buildings;
        private readonly Dictionary<(Entity edge, SiteUse use), SiteRecord> records = new Dictionary<(Entity, SiteUse), SiteRecord>();
        private readonly Dictionary<(Entity edge, SiteUse use), int> positions = new Dictionary<(Entity, SiteUse), int>();

        public IReadOnlyDictionary<(Entity edge, SiteUse use), SiteRecord> Records => records;
        public Counts LastCounts { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            buildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<ResidentialProperty>(), ComponentType.ReadOnly<CommercialProperty>(),
                    ComponentType.ReadOnly<IndustrialProperty>(), ComponentType.ReadOnly<OfficeProperty>(),
                    ComponentType.ReadOnly<UnderConstruction>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                    ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>(),
                },
            });
            Enabled = false;
        }

        protected override void OnUpdate() { }

        public void Refresh()
        {
            records.Clear();
            positions.Clear();
            var counts = new Counts();
            var em = EntityManager;
            using var entities = buildings.ToEntityArray(Allocator.Temp);
            foreach (var entity in entities)
            {
                var building = em.GetComponentData<Building>(entity);
                if (building.m_RoadEdge == Entity.Null) { counts.NoRoad++; continue; }
                var prefab = em.GetComponentData<PrefabRef>(entity).m_Prefab;
                bool underConstruction = em.HasComponent<UnderConstruction>(entity);
                if (underConstruction)
                {
                    var next = em.GetComponentData<UnderConstruction>(entity).m_NewPrefab;
                    if (next != Entity.Null) prefab = next;
                }
                if (!em.HasComponent<BuildingPropertyData>(prefab))
                {
                    if (underConstruction) counts.UnderConstructionSkipped++;
                    continue;
                }
                counts.Buildings++;
                var property = em.GetComponentData<BuildingPropertyData>(prefab);
                var position = em.GetComponentData<Transform>(entity).m_Position;

                int homes = property.CountProperties(AreaType.Residential);
                int shops = property.CountProperties(AreaType.Commercial);
                int works = property.CountProperties(AreaType.Industrial);
                SiteUse workUse = em.HasComponent<OfficeProperty>(entity) ? SiteUse.Office : SiteUse.Industrial;
                SiteUse? companyUse = shops > 0 ? SiteUse.Commercial : works > 0 ? workUse : (SiteUse?)null;

                if (homes > 0) Add(building.m_RoadEdge, SiteUse.Residential, position.x, position.z, homes, underConstruction);
                if (shops > 0) Add(building.m_RoadEdge, SiteUse.Commercial, position.x, position.z, shops, underConstruction);
                if (works > 0) Add(building.m_RoadEdge, workUse, position.x, position.z, works, underConstruction);

                if (underConstruction || !em.HasBuffer<Renter>(entity)) continue;
                var renters = em.GetBuffer<Renter>(entity, true);
                for (int i = 0; i < renters.Length; i++)
                {
                    var renter = renters[i].m_Renter;
                    if (em.HasComponent<CompanyData>(renter))
                    {
                        if (companyUse == null) continue;
                        var key = (building.m_RoadEdge, companyUse.Value);
                        var record = records[key];
                        record.Occupied++;
                        if (em.HasComponent<CompanyStatisticData>(renter))
                        {
                            var stats = em.GetComponentData<CompanyStatisticData>(renter);
                            record.Companies++;
                            record.Customers += stats.m_MonthlyCustomerCount;
                            record.Income += stats.m_Income;
                            record.BuyingCost += stats.m_MonthlyCostBuyingResources;
                            record.Wages += stats.m_WagePaid;
                            record.Rent += stats.m_RentPaid;
                        }
                        records[key] = record;
                    }
                    else if (homes > 0)
                    {
                        var key = (building.m_RoadEdge, SiteUse.Residential);
                        var record = records[key];
                        record.Occupied++;
                        records[key] = record;
                    }
                }
            }
            LastCounts = counts;
        }

        // The record's position is the mean position of the buildings that make it up.
        private void Add(Entity edge, SiteUse use, float x, float z, int units, bool underConstruction)
        {
            var key = (edge, use);
            records.TryGetValue(key, out var record);
            positions.TryGetValue(key, out int n);
            record.Use = use;
            record.X = (record.X * n + x) / (n + 1);
            record.Z = (record.Z * n + z) / (n + 1);
            positions[key] = n + 1;
            if (underConstruction) record.UnderConstruction += units; else record.Units += units;
            records[key] = record;
        }
    }
}
