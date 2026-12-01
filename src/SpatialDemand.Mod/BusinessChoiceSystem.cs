using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Agents;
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

namespace SpatialDemand.Mod
{
    // Capability: business type by site. Off leaves business entry to the game,
    // Observe logs proposals, Apply opens at most one additional company per game day.
    // It reads quotes from the shared BusinessQuotes service and never calls into
    // another capability. Vanilla initialization constructs the chosen template.
    public partial class BusinessChoiceSystem : GameSystemBase
    {
        private EntityQuery sites, receipts, entries;
        private SimulationSystem simulation = null!;
        private BusinessQuotes quotes = null!;
        private EndFrameBarrier barrier = null!;
        private bool faulted;
        private int cursor;
        private long evaluated, proposed, submitted, settled, recovered;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            quotes = World.GetOrCreateSystemManaged<BusinessQuotes>();
            barrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
            sites = GetEntityQuery(ComponentType.ReadOnly<PropertyOnMarket>(), ComponentType.ReadOnly<PrefabRef>(),
                ComponentType.ReadOnly<Renter>(), ComponentType.ReadOnly<Game.Objects.Transform>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>());
            receipts = GetEntityQuery(ComponentType.ReadOnly<PendingBusiness>(), ComponentType.Exclude<Created>());
            entries = GetEntityQuery(ComponentType.ReadOnly<BusinessEntry>());
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 256;

        protected override void OnUpdate()
        {
            if (Mod.Settings == null) return;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                EntityManager.CompleteAllTrackedJobs();
                // Receipts are checked even when the capability is off.
                Reconcile();
                if (Mod.Settings.BusinessSites == CapabilityMode.Off || faulted) return;
                bool apply = Mod.Settings.BusinessSites == CapabilityMode.Apply;
                var buyers = quotes.ReadBuyers();
                var sellers = quotes.ReadSellers();
                var book = quotes.MakeMarket(buyers, sellers);
                var reasons = new Dictionary<string, int>();
                bool cooldown = false;
                using (var recent = entries.ToComponentDataArray<BusinessEntry>(Allocator.Temp))
                    foreach (var entry in recent)
                        cooldown |= unchecked(simulation.frameIndex - entry.Frame) < 262144;
                int scanned = 0, compatible = 0;
                using var buildings = sites.ToEntityArray(Allocator.Temp);
                // Bounded work, rotating through premises rather than rescanning the city each frame.
                for (int i = 0; i < Math.Min(buildings.Length, 16); i++)
                {
                    var building = buildings[(cursor + i) % buildings.Length];
                    scanned++;
                    if (!Available(building)) { Count(reasons, "unavailable-premises"); continue; }
                    var options = quotes.SiteActivities(building);
                    var prefabs = new Dictionary<long, Entity>();
                    foreach (var (option, prefab) in options)
                    {
                        compatible++; evaluated++;
                        prefabs[option.Id] = prefab;
                        Count(reasons, book.Evaluate(option).Reason);
                    }
                    var best = book.Choose(options.Select(o => o.Activity));
                    if (best == null) continue;
                    proposed++;
                    var chosen = prefabs[best.Activity.Id];
                    Mod.Log.Info($"business choice sector={quotes.Sector(best.Activity)}, property={Id(building)}, prefab={Id(chosen)}, output={(Resource)best.Activity.Output}, quantity={best.Quantity:F2}, revenue={best.Revenue:F2}, inputs={best.InputCost:F2}, fixedCost={best.Activity.FixedCost:F2}, surplus={best.Profit:F2}, mode={Mod.Settings.BusinessSites}, cooldown={cooldown}; forecast=current-orders, transport=game-freight-cost-on-straight-line, prices=checkout-quotes");
                    book.Commit(best); // Reserve projected buyers and inputs before considering another site.
                    if (!apply || cooldown) continue;
                    var commands = barrier.CreateCommandBuffer();
                    var company = commands.CreateEntity(EntityManager.GetComponentData<ArchetypeData>(chosen).m_Archetype);
                    commands.SetComponent(company, new PrefabRef { m_Prefab = chosen });
                    commands.AddComponent(company, new PropertyRenter { m_Property = building });
                    commands.AddComponent(company, new PendingBusiness { Property = building, Frame = simulation.frameIndex });
                    commands.AddComponent(company, new BusinessEntry { Frame = simulation.frameIndex });
                    submitted++; cooldown = true;
                }
                cursor = buildings.Length == 0 ? 0 : (cursor + scanned) % buildings.Length;
                Mod.Log.Info($"business status frame={simulation.frameIndex}, mode={Mod.Settings.BusinessSites}, buyers={buyers.Count}/{quotes.OpenOrderCount}, suppliers={sellers.Count}, sites={scanned}/{buildings.Length}, compatible={compatible}, evaluated={evaluated}, proposed={proposed}, submitted={submitted}, settled={settled}, recovered={recovered}, pending={receipts.CalculateEntityCount()}, cooldown={cooldown}, ms={timer.Elapsed.TotalMilliseconds:F2}, reasons={string.Join(";", reasons.Select(p => p.Key + "=" + p.Value))}; samples-capped=512, entry-cap=one-per-game-day");
            }
            catch (Exception error)
            {
                faulted = true;
                Mod.Log.Error(error, "Business selection stopped for this session; vanilla company systems remain enabled.");
            }
        }

        private bool Available(Entity building)
        {
            if (EntityManager.HasComponent<Signature>(building) || EntityManager.HasComponent<Abandoned>(building) || EntityManager.HasComponent<Condemned>(building) ||
                EntityManager.HasComponent<Destroyed>(building) || EntityManager.HasComponent<Game.Objects.UnderConstruction>(building)) return false;
            foreach (var renter in EntityManager.GetBuffer<Renter>(building, true))
                if (EntityManager.HasComponent<CompanyData>(renter.m_Renter)) return false;
            return true;
        }

        private void Reconcile()
        {
            using var entities = receipts.ToEntityArray(Allocator.Temp);
            foreach (var entity in entities)
            {
                var receipt = EntityManager.GetComponentData<PendingBusiness>(entity);
                if (simulation.frameIndex == receipt.Frame) continue;
                bool found = EntityManager.HasBuffer<Renter>(receipt.Property) &&
                    EntityManager.GetBuffer<Renter>(receipt.Property, true).Any(r => r.m_Renter == entity);
                if (found) settled++;
                else
                {
                    // Let the game's property finder relocate a refused entrant with its chosen activity.
                    if (EntityManager.HasComponent<PropertyRenter>(entity)) EntityManager.RemoveComponent<PropertyRenter>(entity);
                    if (EntityManager.HasComponent<PropertySeeker>(entity)) EntityManager.SetComponentEnabled<PropertySeeker>(entity, true);
                    recovered++;
                }
                Mod.Log.Info($"business settlement company={Id(entity)}, property={Id(receipt.Property)}, result={(found ? "settled" : "delegated-to-property-search")}");
                EntityManager.RemoveComponent<PendingBusiness>(entity);
            }
        }

        private static void Count(Dictionary<string, int> counts, string key) { counts.TryGetValue(key, out int n); counts[key] = n + 1; }
        private static long Id(Entity entity) => ((long)entity.Version << 32) | (uint)entity.Index;
    }

    public struct BusinessEntry : IComponentData, ISerializable
    {
        public uint Frame;
        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter { writer.Write(Frame); }
        public void Deserialize<TReader>(TReader reader) where TReader : IReader { reader.Read(out Frame); }
    }
    public struct PendingBusiness : IComponentData, ISerializable
    {
        public Entity Property;
        public uint Frame;
        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter { writer.Write(Property); writer.Write(Frame); }
        public void Deserialize<TReader>(TReader reader) where TReader : IReader { reader.Read(out Property); reader.Read(out Frame); }
    }
}
