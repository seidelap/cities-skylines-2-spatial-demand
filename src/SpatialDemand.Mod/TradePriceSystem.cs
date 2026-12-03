using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.Serialization.Entities;
using Game;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace SpatialDemand.Mod
{
    // Capability: outside trade prices with depth. The game prices every product at one
    // figure, which is also what the outside world pays or charges at any quantity. Here
    // a product the city exports heavily drifts cheaper, and one it imports heavily
    // drifts dearer, within a set depth. The city's trade position is the game's own
    // running net trade per product. Because every price in the game is anchored to
    // that one figure, everything (companies, shops, statistics) sees the same price.
    //
    // Observe logs the prices it would set. Apply writes them to the product's price;
    // Release restores the originals. Prices are prefab data: the game sets them once
    // when it starts and never saves them, so nothing of this reaches a save, and a
    // changed price lasts across loads until Release restores it. How far each price has
    // drifted is saved with the city, so prices carry on from there after a load rather
    // than jumping back to the game's.
    public partial class TradePriceSystem : CapabilitySystem, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        private TradeSystem trade = null!;
        private ResourceSystem resourceSystem = null!;
        private SimulationSystem simulation = null!;
        private FieldInfo? balancesField;
        private readonly Dictionary<Resource, float2> original = new Dictionary<Resource, float2>();
        private readonly Dictionary<Resource, double> multiplier = new Dictionary<Resource, double>();
        private uint lastLog;
        private bool applying;

        protected override string CapabilityName => "trade-prices";
        protected override CapabilityMode RequestedMode => Mod.Settings?.TradePrices ?? CapabilityMode.Off;
        // Same interval as the game's trade update; scheduled right after it.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => GameReads.FramesPerDay / 128;

        protected override void OnCreate()
        {
            base.OnCreate();
            trade = World.GetOrCreateSystemManaged<TradeSystem>();
            resourceSystem = World.GetOrCreateSystemManaged<ResourceSystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            balancesField = typeof(TradeSystem).GetField("m_TradeBalances", BindingFlags.Instance | BindingFlags.NonPublic);
        }

        // Another city has its own trade position: its prices start from the originals,
        // unless its save says how far they had drifted.
        protected override void ForgetCity() { multiplier.Clear(); }
        protected override void SwitchedOff() => ForgetCity();

        public void SetDefaults(Context context) => multiplier.Clear();

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(SaveFormat);
            // Whether these were prices in force or only what Observe had worked out:
            // Apply does not start from Observe's figures.
            writer.Write(applying);
            writer.Write(multiplier.Count);
            foreach (var kv in multiplier) { writer.Write((ulong)kv.Key); writer.Write(kv.Value); }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            multiplier.Clear();
            reader.Read(out int format);
            if (!KnownFormat(CapabilityName, format, SaveFormat)) return;
            reader.Read(out bool wasApplying);
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out ulong resource);
                reader.Read(out double value);
                if (value > 0) multiplier[(Resource)resource] = value;
            }
            // With the capability off nothing keeps these current, so they are not kept.
            if (RequestedMode == CapabilityMode.Off) { multiplier.Clear(); return; }
            applying = wasApplying;
            Mod.Log.Info($"trade-prices read {multiplier.Count} products' price drift from the save (format {format}, {(wasApplying ? "in force" : "observed only")})");
        }

        public override void Release()
        {
            applying = false;
            if (original.Count == 0) return;
            EntityManager.CompleteAllTrackedJobs();
            var prefabs = resourceSystem.GetPrefabs();
            foreach (var entry in original)
            {
                var entity = prefabs[entry.Key];
                if (entity == Entity.Null || !EntityManager.HasComponent<ResourceData>(entity)) continue;
                var data = EntityManager.GetComponentData<ResourceData>(entity);
                data.m_Price = entry.Value;
                EntityManager.SetComponentData(entity, data);
            }
            Mod.Log.Info($"trade-prices released: {original.Count} product prices restored");
            original.Clear();
            multiplier.Clear();
        }

        public override void Maintain() { }

        public override void Run(bool apply)
        {
            if (balancesField == null) throw new InvalidOperationException("TradeSystem.m_TradeBalances not found in this game version");
            EntityManager.CompleteAllTrackedJobs();
            var balances = (NativeArray<int>)balancesField.GetValue(trade);
            if (!balances.IsCreated) return;
            // Apply starts from the game's prices and drifts from there, whatever
            // Observe had worked out before it.
            if (apply && !applying) multiplier.Clear();
            applying = apply;
            var rules = new TradeDepthRules
            {
                Depth = (Mod.Settings?.TradeDepthPercent ?? 30) / 100.0,
                HalfVolume = Math.Max(1, Mod.Settings?.TradeHalfVolume ?? 20000),
            };
            // At most a quarter of the depth per game day.
            double maxStep = rules.Depth / 4 / 128;
            var prefabs = resourceSystem.GetPrefabs();
            var em = EntityManager;
            var report = new List<(Resource r, int net, double mult, double target, float basePrice)>();
            var iterator = ResourceIterator.GetIterator();
            while (iterator.Next())
            {
                var resource = iterator.resource;
                var entity = prefabs[resource];
                if (entity == Entity.Null || !em.HasComponent<ResourceData>(entity)) continue;
                var data = em.GetComponentData<ResourceData>(entity);
                if (!data.m_IsTradable) continue;
                int index = EconomyUtils.GetResourceIndex(resource);
                if (index < 0 || index >= balances.Length) continue;
                if (!original.ContainsKey(resource)) original[resource] = data.m_Price;
                var basePrice = original[resource];
                if (!(basePrice.x > 0)) continue;
                int net = balances[index];
                double target = TradeDepth.Target(net, rules);
                multiplier.TryGetValue(resource, out double current);
                if (current == 0) current = 1;
                double next = TradeDepth.Approach(current, target, maxStep);
                multiplier[resource] = next;
                if (apply)
                {
                    data.m_Price = new float2((float)(basePrice.x * next), basePrice.y);
                    em.SetComponentData(entity, data);
                }
                report.Add((resource, net, next, target, basePrice.x));
            }
            if (!apply)
            {
                // Observe holds no prices: forget originals so Apply later starts from the game's.
                original.Clear();
            }
            uint frame = simulation.frameIndex;
            if (unchecked(frame - lastLog) >= 16384)
            {
                lastLog = frame;
                var moved = report.Where(p => Math.Abs(p.mult - 1) > 0.001).OrderByDescending(p => Math.Abs(p.target - 1)).Take(6).ToList();
                Mod.Log.Info($"trade-prices {(apply ? "set" : "would set")}: {report.Count} tradable products, {report.Count(p => p.net > 0)} net exported, {report.Count(p => p.net < 0)} net imported, {moved.Count(p => true)} moved; " +
                             string.Join("; ", moved.Select(p => $"{p.r} net {p.net:+#;-#;0} -> price x{p.mult:F3} (heading to x{p.target:F3}, base {p.basePrice:F1})")));
            }
        }
    }
}
