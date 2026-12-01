using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace SpatialDemand.Mod
{
    // Shared, read-only business quotes: buyers, stocked sellers and the business
    // types a building could hold. Any capability may call it; it never writes to the
    // game. It is not scheduled: callers complete outstanding jobs before using it.
    public partial class BusinessQuotes : GameSystemBase
    {
        private EntityQuery templates, requests, suppliers, economy;
        private ResourceSystem resources = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            resources = World.GetOrCreateSystemManaged<ResourceSystem>();
            templates = GetEntityQuery(ComponentType.ReadOnly<ArchetypeData>(), ComponentType.ReadOnly<IndustrialProcessData>(),
                ComponentType.ReadOnly<WorkplaceData>(), ComponentType.Exclude<ExtractorCompanyData>(), ComponentType.Exclude<StorageCompanyData>());
            requests = GetEntityQuery(ComponentType.ReadOnly<ResourceBuyer>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            suppliers = GetEntityQuery(new EntityQueryDesc {
                All = new[] { ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Resources>() },
                Any = new[] { ComponentType.ReadOnly<ResourceSeller>(), ComponentType.ReadOnly<Game.Companies.StorageCompany>(), ComponentType.ReadOnly<Game.Buildings.CargoTransportStation>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Destroyed>(),
                    ComponentType.ReadOnly<Game.Routes.ShipStop>(), ComponentType.ReadOnly<Game.Routes.AirplaneStop>(), ComponentType.ReadOnly<Game.Routes.TrainStop>() }
            });
            economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        protected override void OnUpdate() { }

        internal int OpenOrderCount => requests.CalculateEntityCount();

        internal BusinessMarket ReadMarket() => MakeMarket(ReadBuyers(), ReadSellers());

        internal BusinessMarket MakeMarket(List<Purchase> buyers, List<StockOffer> sellers)
            => new BusinessMarket(buyers, sellers, Mod.Settings!.BusinessRangeMetres, 0, TransportQuote);

        // Every compatible business type for a real vacant building, at its asking rent.
        internal List<(BusinessActivity Activity, Entity Template)> SiteActivities(Entity building)
        {
            var result = new List<(BusinessActivity Activity, Entity Template)>();
            if (economy.IsEmptyIgnoreFilter) return result;
            var parameters = economy.GetSingleton<EconomyParameterData>();
            Entity buildingPrefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
            float3 position = EntityManager.GetComponentData<Game.Objects.Transform>(building).m_Position;
            double rent = Math.Max(0, EntityManager.GetComponentData<PropertyOnMarket>(building).m_AskingRent);
            using var prefabs = templates.ToEntityArray(Allocator.Temp);
            foreach (var prefab in prefabs)
                if (TryActivity(buildingPrefab, position, Id(building), rent, prefab, parameters, out var activity))
                    result.Add((activity, prefab));
            return result;
        }

        // Every compatible business type for a proposed building at a given rent.
        internal List<BusinessActivity> Activities(Entity buildingPrefab, float3 position, long site, double rent)
        {
            var result = new List<BusinessActivity>();
            if (economy.IsEmptyIgnoreFilter) return result;
            var parameters = economy.GetSingleton<EconomyParameterData>();
            using var prefabs = templates.ToEntityArray(Allocator.Temp);
            foreach (var prefab in prefabs)
                if (TryActivity(buildingPrefab, position, site, rent, prefab, parameters, out var activity)) result.Add(activity);
            return result;
        }

        internal string Sector(BusinessActivity activity) => activity.Retail ? "commercial" :
            (Data((Resource)activity.Output).m_Weight == 0 ? "office" : "industrial");

        // Quote only the new leg. Seller prices already include their embedded upstream
        // trade costs. Game freight uses resource weight and actual proposed shipment size;
        // distance is still an estimate, not proof of a usable road connection.
        private double TransportQuote(long resource, double quantity, double distance, bool retail)
        {
            if (retail)
            {
                double speed = Mod.Settings!.TravelSpeedKph;
                if (speed <= 0 || double.IsNaN(speed) || double.IsInfinity(speed)) return double.PositiveInfinity;
                return distance / 1000 / speed * Mod.Settings.TravelTimeValuePerHour;
            }
            if (quantity > int.MaxValue || distance > float.MaxValue) return double.PositiveInfinity;
            var data = Data((Resource)resource);
            if (data.m_Weight < 0 || !math.isfinite(data.m_Weight)) return double.PositiveInfinity;
            int cost = EconomyUtils.GetTransportCost((float)distance, (Resource)resource, (int)Math.Ceiling(quantity), data.m_Weight);
            return cost >= 0 ? cost : double.PositiveInfinity;
        }

        internal List<Purchase> ReadBuyers()
        {
            var result = new List<Purchase>();
            using var entities = requests.ToEntityArray(Allocator.Temp);
            foreach (var entity in entities.Take(512))
            {
                var buyer = EntityManager.GetComponentData<ResourceBuyer>(entity);
                if (buyer.m_AmountNeeded <= 0 || buyer.m_ResourceNeeded == Resource.NoResource || !math.all(math.isfinite(buyer.m_Location))) continue;
                bool retail = EntityManager.HasComponent<Game.Citizens.Household>(buyer.m_Payer);
                // Never invent purchasing power for an unobservable payer.
                if (!EntityManager.HasBuffer<Resources>(buyer.m_Payer)) continue;
                int money = EconomyUtils.GetResources(Resource.Money, EntityManager.GetBuffer<Resources>(buyer.m_Payer, true));
                double spendable = retail ? Math.Max(0d, (double)money - HouseholdBehaviorSystem.kMinimumShoppingMoney) : Math.Max(0, money);
                double budget = spendable / buyer.m_AmountNeeded;
                result.Add(new Purchase { Id = Id(entity), Resource = (long)buyer.m_ResourceNeeded, Quantity = buyer.m_AmountNeeded,
                    BudgetPerUnit = budget, Retail = retail, X = buyer.m_Location.x, Z = buyer.m_Location.z });
            }
            return result;
        }

        internal List<StockOffer> ReadSellers()
        {
            var result = new List<StockOffer>();
            var data = GetComponentLookup<ResourceData>(true);
            var resourcePrefabs = resources.GetPrefabs();
            var trucks = GetComponentLookup<Game.Vehicles.DeliveryTruck>(true);
            var guests = GetBufferLookup<Game.Vehicles.GuestVehicle>(true);
            var layouts = GetBufferLookup<Game.Vehicles.LayoutElement>(true);
            using var entities = suppliers.ToEntityArray(Allocator.Temp);
            long quoteId = 0;
            foreach (var entity in entities.OrderBy(Id).Take(512))
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(entity).m_Prefab;
                var building = EntityManager.HasComponent<PropertyRenter>(entity)
                    ? EntityManager.GetComponentData<PropertyRenter>(entity).m_Property : entity;
                if (!EntityManager.HasComponent<Game.Objects.Transform>(building) || EntityManager.HasComponent<Abandoned>(building) ||
                    EntityManager.HasComponent<Condemned>(building) || EntityManager.HasComponent<Destroyed>(building)) continue;
                if (EntityManager.HasComponent<Game.Buildings.Building>(building) && BuildingUtils.CheckOption(
                    EntityManager.GetComponentData<Game.Buildings.Building>(building), BuildingOption.Inactive)) continue;
                bool retail = EntityManager.HasComponent<ServiceAvailable>(entity);
                Resource allowed = EntityManager.HasComponent<StorageCompanyData>(prefab) && !retail
                    ? EntityManager.GetComponentData<StorageCompanyData>(prefab).m_StoredResources
                    : EntityManager.HasComponent<IndustrialProcessData>(prefab)
                        ? EntityManager.GetComponentData<IndustrialProcessData>(prefab).m_Output.m_Resource : Resource.NoResource;
                var position = EntityManager.GetComponentData<Game.Objects.Transform>(building).m_Position;
                foreach (var stock in EntityManager.GetBuffer<Resources>(entity, true))
                {
                    if (stock.m_Resource == Resource.Money || stock.m_Resource == Resource.NoResource || (allowed & stock.m_Resource) == 0) continue;
                    int reserved = Game.Vehicles.VehicleUtils.GetAllBuyingResourcesTrucks(entity, stock.m_Resource, ref trucks, ref guests, ref layouts);
                    int amount = stock.m_Amount - reserved;
                    if (amount <= 0 || !ShoppingPriceQuote.TryGet(EntityManager, resourcePrefabs, ref data, entity, stock.m_Resource, retail, out var quote)) continue;
                    // Per-resource IDs are local to this snapshot; outside connections and
                    // warehouses may offer several resources. Never fabricate import stock.
                    result.Add(new StockOffer { Id = ++quoteId, Resource = (long)stock.m_Resource,
                        Quantity = amount, Price = quote.UnitPrice, Retail = retail, X = position.x, Z = position.z });
                }
            }
            return result;
        }

        private bool TryActivity(Entity buildingPrefab, float3 position, long site, double rent,
            Entity prefab, EconomyParameterData parameters, out BusinessActivity activity)
        {
            activity = null!;
            bool retail = EntityManager.HasComponent<CommercialCompanyData>(prefab);
            if (!retail && !EntityManager.HasComponent<IndustrialCompanyData>(prefab)) return false;
            if (!EntityManager.HasComponent<BuildingPropertyData>(buildingPrefab) || !EntityManager.HasComponent<SpawnableBuildingData>(buildingPrefab)) return false;
            var property = EntityManager.GetComponentData<BuildingPropertyData>(buildingPrefab);
            var process = EntityManager.GetComponentData<IndustrialProcessData>(prefab);
            var output = process.m_Output.m_Resource;
            if (process.m_Output.m_Amount <= 0 || output == Resource.NoResource ||
                ((retail ? property.m_AllowedSold : property.m_AllowedManufactured) & output) == 0) return false;
            if ((process.m_Input1.m_Resource & property.m_AllowedInput) != process.m_Input1.m_Resource ||
                (process.m_Input2.m_Resource & property.m_AllowedInput) != process.m_Input2.m_Resource) return false;
            var workplace = EntityManager.GetComponentData<WorkplaceData>(prefab);
            var data = Data(output);
            if (data.m_Price.x <= 0 || (retail ? data.m_NeededWorkPerUnit.y : data.m_NeededWorkPerUnit.x) <= 0) return false;
            int level = EntityManager.GetComponentData<SpawnableBuildingData>(buildingPrefab).m_Level;
            int workers = Math.Max(1, workplace.m_MaxWorkers);
            activity = new BusinessActivity { Id = Id(prefab), Site = site, Retail = retail, Output = (long)output,
                X = position.x, Z = position.z, Price = retail ? data.m_Price.y : data.m_Price.x,
                Capacity = EconomyUtils.GetCompanyProductionPerDay(1f, workers, level, !retail, workplace, process, data, ref parameters),
                FixedCost = Math.Max(0, rent) +
                    Math.Max(0, EconomyUtils.CalculateTotalWage(workers, workplace.m_Complexity, level, parameters)) };
            AddInput(activity, process.m_Input1, process.m_Output.m_Amount);
            AddInput(activity, process.m_Input2, process.m_Output.m_Amount);
            return true;
        }

        private ResourceData Data(Resource resource)
        {
            var prefab = resources.GetPrefab(resource);
            return EntityManager.HasComponent<ResourceData>(prefab) ? EntityManager.GetComponentData<ResourceData>(prefab) : default;
        }
        private static void AddInput(BusinessActivity a, ResourceStack input, int output)
        {
            if (input.m_Resource == Resource.NoResource || input.m_Amount <= 0) return;
            long key = (long)input.m_Resource;
            a.Inputs.TryGetValue(key, out double previous);
            a.Inputs[key] = previous + input.m_Amount / (double)output;
        }
        private static long Id(Entity entity) => ((long)entity.Version << 32) | (uint)entity.Index;
    }
}
