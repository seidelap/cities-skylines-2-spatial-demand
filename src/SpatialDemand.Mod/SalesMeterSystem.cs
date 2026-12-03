using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Shared read-only service: how many units each shop really sells. The game records
    // customers but not units or takings, and its income figure is what the staff could
    // serve, not what was bought. Every sale takes the product out of the shop's stock
    // at once, so the falls in that stock, added up, are the units sold. It runs only
    // while quotes follow the game's accounts or the prediction check is on.
    public partial class SalesMeterSystem : GameSystemBase
    {
        private sealed class Meter
        {
            public int Stock;
            public uint Since, Last;
            public double Sold;
            // Units and money on the readings where both moved, for takings per unit;
            // and the shop's price factor added up over every reading.
            public int Money;
            public double MatchedUnits, Takings, FactorSum;
            public int Readings;
        }

        private const int Every = 64;
        // How long a shop is watched before its figure is used.
        private const uint Enough = GameReads.FramesPerDay / 4;

        private EntityQuery shops;
        private SimulationSystem simulation = null!;
        private readonly Dictionary<Entity, Meter> meters = new Dictionary<Entity, Meter>();

        // Quotes need each shop's units sold wherever a capability reads them.
        private static bool Wanted => Mod.Settings != null &&
            (Mod.Settings.BusinessSites != CapabilityMode.Off || Mod.Settings.MarketLandValue != CapabilityMode.Off ||
             Mod.Settings.Construction != CapabilityMode.Off || Mod.Settings.CompanyEntry != CapabilityMode.Off ||
             Mod.Settings.PredictionCheck == DiagnosticMode.Observe);

        public override int GetUpdateInterval(SystemUpdatePhase phase) => Every;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            shops = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<ServiceAvailable>(), ComponentType.ReadOnly<Game.Economy.Resources>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            meters.Clear();
        }

        protected override void OnUpdate()
        {
            if (!Wanted) { if (meters.Count > 0) meters.Clear(); return; }
            var em = EntityManager;
            em.CompleteDependencyBeforeRO<Game.Economy.Resources>();
            uint frame = simulation.frameIndex;
            using var entities = shops.ToEntityArray(Allocator.Temp);
            foreach (var shop in entities)
            {
                var prefab = em.GetComponentData<PrefabRef>(shop).m_Prefab;
                if (!em.HasComponent<IndustrialProcessData>(prefab)) continue;
                var output = em.GetComponentData<IndustrialProcessData>(prefab).m_Output.m_Resource;
                if (output == Resource.NoResource) continue;
                var held = em.GetBuffer<Game.Economy.Resources>(shop, true);
                int stock = EconomyUtils.GetResources(output, held);
                int money = EconomyUtils.GetResources(Resource.Money, held);
                if (!meters.TryGetValue(shop, out var m)) { meters[shop] = new Meter { Stock = stock, Money = money, Since = frame, Last = frame }; continue; }
                if (stock < m.Stock)
                {
                    m.Sold += m.Stock - stock;
                    if (money > m.Money) { m.MatchedUnits += m.Stock - stock; m.Takings += money - m.Money; }
                }
                if (em.HasComponent<ServiceCompanyData>(prefab))
                {
                    int most = em.GetComponentData<ServiceCompanyData>(prefab).m_MaxService;
                    if (most > 0)
                    {
                        m.FactorSum += EconomyUtils.GetServicePriceMultiplier(em.GetComponentData<ServiceAvailable>(shop).m_ServiceAvailable, most);
                        m.Readings++;
                    }
                }
                m.Stock = stock; m.Money = money;
                m.Last = frame;
            }
            if ((frame & 4095) < Every)
                foreach (var gone in meters.Keys.Where(c => !em.Exists(c)).ToList()) meters.Remove(gone);
        }

        // Units a shop sells in a game day, or null while it has not been watched long
        // enough to say.
        public double? UnitsPerDay(Entity shop)
        {
            if (!meters.TryGetValue(shop, out var m)) return null;
            uint age = unchecked(m.Last - m.Since);
            return age >= Enough ? m.Sold * GameReads.FramesPerDay / age : (double?)null;
        }

        // Money a shop took per unit sold, on the readings where a sale showed in both
        // its stock and its money. Null until it has sold something while watched.
        public double? TakingsPerUnit(Entity shop) =>
            meters.TryGetValue(shop, out var m) && unchecked(m.Last - m.Since) >= Enough && m.MatchedUnits > 0 ? m.Takings / m.MatchedUnits : (double?)null;

        // What all watched shops together take in a game day: units sold at the money
        // each took per unit. Zero until some shop has been watched long enough.
        public double CityTakingsPerDay()
        {
            double total = 0;
            foreach (var m in meters.Values)
            {
                uint age = unchecked(m.Last - m.Since);
                if (age < Enough || !(m.MatchedUnits > 0)) continue;
                total += m.Sold * (m.Takings / m.MatchedUnits) * GameReads.FramesPerDay / age;
            }
            return total;
        }

        // The shop's price factor averaged over the time it was watched.
        public double? AverageFactor(Entity shop) =>
            meters.TryGetValue(shop, out var m) && unchecked(m.Last - m.Since) >= Enough && m.Readings > 0 ? m.FactorSum / m.Readings : (double?)null;
    }
}
