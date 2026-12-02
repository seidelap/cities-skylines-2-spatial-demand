using System;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.City;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Shared read-only service: what a household pays in a day for the home itself
    // besides rent: its share of the building's upkeep and of the city's fees for
    // power, water, sewage and garbage. What a home is worth to a household is worked
    // out from its rent and these. It never writes to the game.
    public partial class HouseholdCosts : GameSystemBase
    {
        private CitySystem citySystem = null!;
        private uint refreshed = uint.MaxValue;
        private float feeElectricity, feeWater, feeGarbage;

        protected override void OnCreate()
        {
            base.OnCreate();
            citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            Enabled = false;
        }

        protected override void OnUpdate() { }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            refreshed = uint.MaxValue;
        }

        // Reads the city's fees. Call after completing jobs; it does the work at most
        // every 4096 frames.
        public void Refresh(uint frame)
        {
            if (refreshed != uint.MaxValue && unchecked(frame - refreshed) < 4096) return;
            refreshed = frame;
            var em = EntityManager;
            var city = citySystem.City;
            if (city == Entity.Null || !em.HasBuffer<ServiceFee>(city)) return;
            var fees = em.GetBuffer<ServiceFee>(city, true);
            feeElectricity = ServiceFeeSystem.GetFee(PlayerResource.Electricity, fees);
            feeWater = ServiceFeeSystem.GetFee(PlayerResource.Water, fees);
            feeGarbage = ServiceFeeSystem.GetFee(PlayerResource.Garbage, fees);
        }

        // What one household pays in a day for the home itself besides rent. For a
        // building that does not stand yet, from what its type is rated to use.
        public double HomeBills(Entity building, Entity prefab, EconomyParameterData economy)
        {
            var em = EntityManager;
            if (prefab == Entity.Null || !em.HasComponent<ConsumptionData>(prefab)) return 0;
            var rated = em.GetComponentData<ConsumptionData>(prefab);
            bool standing = building != Entity.Null && em.Exists(building) && em.HasBuffer<Renter>(building);
            int renters = 0, households = 0;
            if (standing)
                foreach (var r in em.GetBuffer<Renter>(building, true))
                {
                    renters++;
                    if (em.HasComponent<Household>(r.m_Renter)) households++;
                }
            bool mixed = false; int homes = 1;
            if (em.HasComponent<BuildingPropertyData>(prefab))
            {
                var property = em.GetComponentData<BuildingPropertyData>(prefab);
                mixed = PropertyUtils.IsMixedBuilding(property);
                homes = Math.Max(1, property.CountProperties(Game.Zones.AreaType.Residential));
            }
            // An empty or unbuilt building is taken as full, which is when it is cheapest per home.
            if (renters == 0) { renters = homes + (mixed ? 1 : 0); households = homes; }
            double power = rated.m_ElectricityConsumption, water = 2.0 * rated.m_WaterConsumption;
            if (standing)
            {
                if (em.HasComponent<ElectricityConsumer>(building)) power = em.GetComponentData<ElectricityConsumer>(building).m_FulfilledConsumption;
                if (em.HasComponent<WaterConsumer>(building))
                {
                    var w = em.GetComponentData<WaterConsumer>(building);
                    water = w.m_FulfilledFresh + w.m_FulfilledSewage;
                }
            }
            double garbage = rated.m_GarbageAccumulation * feeGarbage;
            garbage = mixed ? garbage * (1 - economy.m_MixedBuildingCompanyRentPercentage) / Math.Max(1, households) : garbage / renters;
            return Ledger.Upkeep(rated.m_Upkeep, renters) + (power * feeElectricity + water * feeWater) / renters + garbage;
        }
    }
}
