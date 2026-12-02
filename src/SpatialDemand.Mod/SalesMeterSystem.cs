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
        }

        private const int Every = 64;
        // How long a shop is watched before its figure is used.
        private const uint Enough = GameReads.FramesPerDay / 4;

        private EntityQuery shops;
        private SimulationSystem simulation = null!;
        private readonly Dictionary<Entity, Meter> meters = new Dictionary<Entity, Meter>();

        private static bool Wanted => BusinessBook.LedgerMode != CapabilityMode.Off || Mod.Settings?.PredictionCheck == DiagnosticMode.Observe;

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
                int stock = EconomyUtils.GetResources(output, em.GetBuffer<Game.Economy.Resources>(shop, true));
                if (!meters.TryGetValue(shop, out var m)) { meters[shop] = new Meter { Stock = stock, Since = frame, Last = frame }; continue; }
                if (stock < m.Stock) m.Sold += m.Stock - stock;
                m.Stock = stock;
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
    }
}
