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
    // Shared read-only service: what a household spends in a day apart from rent, so
    // that what it would offer for a home is what its income really leaves.
    //   - Shopping, by the game's own rule: a household's stock of goods is counted in
    //     money and runs down at a rate set by its wealth and size.
    //   - Other spending in shops (meals out, entertainment and the like), which the
    //     game pays for separately: what the city's shops take beyond that rule,
    //     shared per resident. Tourists and commuters buy there too, so this errs high.
    //   - School fees for its students, and what it puts by towards the cushion the
    //     game wants before it shops.
    //   - The home's own bills: its share of the building's upkeep and of the city's
    //     fees for power, water, sewage and garbage.
    // Fares, parking and doctor's fees are left out. It never writes to the game.
    public partial class HouseholdCosts : GameSystemBase
    {
        private EntityQuery housed;
        private CitySystem citySystem = null!;
        private SalesMeterSystem sales = null!;
        private uint refreshed = uint.MaxValue;
        private float feeElectricity, feeWater, feeGarbage;
        private readonly float[] feeSchool = new float[5];

        // For the log: what residents spend in shops by the game's rule, what shops
        // took, and the spending per resident that the rule does not explain.
        public double ShoppingByRule { get; private set; }
        public double ShopTakings { get; private set; }
        public double OtherPerResident { get; private set; }
        public int Residents { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            sales = World.GetOrCreateSystemManaged<SalesMeterSystem>();
            housed = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<HouseholdCitizen>(), ComponentType.ReadOnly<Game.Economy.Resources>() },
                None = new[] { ComponentType.ReadOnly<TouristHousehold>(), ComponentType.ReadOnly<CommuterHousehold>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            Enabled = false;
        }

        protected override void OnUpdate() { }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            refreshed = uint.MaxValue;
            OtherPerResident = 0; ShoppingByRule = 0; ShopTakings = 0; Residents = 0;
        }

        // Reads the city's fees and the spending the rule does not explain. Call after
        // completing jobs; it does the work at most every 4096 frames.
        public void Refresh(uint frame, EconomyParameterData economy)
        {
            if (refreshed != uint.MaxValue && unchecked(frame - refreshed) < 4096) return;
            refreshed = frame;
            var em = EntityManager;
            var city = citySystem.City;
            if (city != Entity.Null && em.HasBuffer<ServiceFee>(city))
            {
                var fees = em.GetBuffer<ServiceFee>(city, true);
                feeElectricity = ServiceFeeSystem.GetFee(PlayerResource.Electricity, fees);
                feeWater = ServiceFeeSystem.GetFee(PlayerResource.Water, fees);
                feeGarbage = ServiceFeeSystem.GetFee(PlayerResource.Garbage, fees);
                for (int level = 1; level < feeSchool.Length; level++)
                    feeSchool[level] = ServiceFeeSystem.GetFee(ServiceFeeSystem.GetEducationResource(level), fees);
            }
            double byRule = 0; int residents = 0;
            using (var households = housed.ToEntityArray(Allocator.Temp))
                foreach (var household in households)
                {
                    int members = em.GetBuffer<HouseholdCitizen>(household, true).Length;
                    byRule += Shopping(household, members, economy);
                    residents += members;
                }
            ShoppingByRule = byRule;
            Residents = residents;
            ShopTakings = sales.CityTakingsPerDay();
            OtherPerResident = residents > 0 && ShopTakings > byRule ? (ShopTakings - byRule) / residents : 0;
        }

        private double Shopping(Entity household, int members, EconomyParameterData economy)
        {
            var em = EntityManager;
            int wealth = EconomyUtils.GetHouseholdTotalWealth(em.GetComponentData<Household>(household), em.GetBuffer<Game.Economy.Resources>(household, true));
            return HouseholdBudget.Shopping(HouseholdBehaviorSystem.GetConsumptionMultiplier(economy.m_ResourceConsumptionMultiplier, wealth),
                economy.m_ResourceConsumptionPerCitizen, members, HouseholdBehaviorSystem.kUpdatesPerDay);
        }

        // Everything a household spends in a day apart from rent and its home's bills.
        public double Spending(Entity household, EconomyParameterData economy)
        {
            var em = EntityManager;
            if (!em.HasBuffer<HouseholdCitizen>(household) || !em.HasBuffer<Game.Economy.Resources>(household)) return 0;
            var citizens = em.GetBuffer<HouseholdCitizen>(household, true);
            double school = 0;
            for (int i = 0; i < citizens.Length; i++)
                if (em.HasComponent<Game.Citizens.Student>(citizens[i].m_Citizen))
                {
                    int level = em.GetComponentData<Game.Citizens.Student>(citizens[i].m_Citizen).m_Level;
                    if (level > 0 && level < feeSchool.Length) school += feeSchool[level];
                }
            int money = EconomyUtils.GetResources(Resource.Money, em.GetBuffer<Game.Economy.Resources>(household, true));
            return HouseholdBudget.Spending(Shopping(household, citizens.Length, economy), OtherPerResident * citizens.Length, school, money);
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
