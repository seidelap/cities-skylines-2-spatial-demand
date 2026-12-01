using System;
using Game.Buildings;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Entities;
using CimHousehold = Game.Citizens.Household;

namespace SpatialDemand.Mod
{
    // Read-only quote of one home for one household. Shared by any capability that
    // needs to compare homes; it never changes game state.
    internal static class HomeOffers
    {
        internal static bool TryOffer(EntityManager manager, Entity household, Entity property, Entity current,
            float duration, out HomeOffer offer)
        {
            offer = default;
            if (!manager.Exists(property) || !manager.HasComponent<ResidentialProperty>(property) ||
                manager.HasComponent<Deleted>(property) || manager.HasComponent<Temp>(property) ||
                manager.HasComponent<Abandoned>(property) || manager.HasComponent<Condemned>(property) ||
                manager.HasComponent<Destroyed>(property) ||
                manager.HasComponent<Game.Objects.UnderConstruction>(property) ||
                !manager.HasComponent<PrefabRef>(property) || !manager.HasBuffer<Renter>(property)) return false;
            bool incumbent = property == current;
            if (!incumbent && !manager.HasComponent<PropertyOnMarket>(property)) return false;
            if (incumbent && !manager.HasComponent<PropertyRenter>(household)) return false;
            Entity prefab = manager.GetComponentData<PrefabRef>(property).m_Prefab;
            if (!manager.HasComponent<BuildingPropertyData>(prefab) || !manager.HasComponent<BuildingData>(prefab)) return false;
            var data = manager.GetComponentData<BuildingPropertyData>(prefab);
            if (data.m_ResidentialProperties <= 0) return false;
            int occupied = 0;
            foreach (var renter in manager.GetBuffer<Renter>(property, true))
                if (manager.HasComponent<CimHousehold>(renter.m_Renter)) occupied++;
            var building = manager.GetComponentData<BuildingData>(prefab);
            double space = data.m_SpaceMultiplier * (double)building.m_LotSize.x * building.m_LotSize.y / data.m_ResidentialProperties;
            int rent = incumbent ? manager.GetComponentData<PropertyRenter>(household).m_Rent
                : manager.GetComponentData<PropertyOnMarket>(property).m_AskingRent;
            offer = new HomeOffer(Id(property), rent, space, duration, Math.Max(0, data.m_ResidentialProperties - occupied));
            return true;
        }

        // Entity version is part of the transient key; recycled indices cannot steal a quote.
        internal static long Id(Entity entity) => ((long)entity.Version << 32) | (uint)entity.Index;
    }
}
