using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace SpatialDemand.Mod
{
    // Capability: site-led company entry. The game creates companies only for products
    // with citywide demand, so a vacant site can wait for a type it would suit. Here a
    // site that has stood empty for a while calls for its best business type: of the
    // types the city already has somewhere (so their figures are real), the one that
    // would do best there compared with how its kind does now. Observe logs the call
    // beside the game's citywide demand for that product. Apply creates that company
    // the way the game's own spawner does and submits a rent request for the site;
    // Maintain checks the receipt and hands a refused company to the game's search.
    // How long each premises has stood empty, when each was last called for, the day's
    // entries and the receipts still awaited are saved with the city.
    public partial class CompanyEntrySystem : CapabilitySystem, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        private const int MaxSitesPerRun = 12;
        private struct Pending { public Entity Site; public uint Frame; }

        private BusinessSiteMarket market = null!;
        private PredictionCheckSystem check = null!;
        private PropertyProcessingSystem processing = null!;
        private SimulationSystem simulation = null!;
        private CommercialDemandSystem commercialDemand = null!;
        private IndustrialDemandSystem industrialDemand = null!;
        private EntityQuery templates;
        private readonly Dictionary<Entity, uint> vacantSince = new Dictionary<Entity, uint>();
        private readonly Dictionary<Entity, uint> lastCalled = new Dictionary<Entity, uint>();
        private readonly Dictionary<Entity, Pending> pending = new Dictionary<Entity, Pending>();
        private readonly Queue<uint> recentEntries = new Queue<uint>();
        private long calls, created, settled, refused;
        private uint lastSummary;

        protected override string CapabilityName => "company-entry";
        protected override CapabilityMode RequestedMode => Mod.Settings?.CompanyEntry ?? CapabilityMode.Off;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 256;

        protected override void OnCreate()
        {
            base.OnCreate();
            market = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
            check = World.GetOrCreateSystemManaged<PredictionCheckSystem>();
            processing = World.GetOrCreateSystemManaged<PropertyProcessingSystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            commercialDemand = World.GetOrCreateSystemManaged<CommercialDemandSystem>();
            industrialDemand = World.GetOrCreateSystemManaged<IndustrialDemandSystem>();
            templates = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ArchetypeData>(), ComponentType.ReadOnly<IndustrialProcessData>() },
                Any = new[] { ComponentType.ReadOnly<CommercialCompanyData>(), ComponentType.ReadOnly<IndustrialCompanyData>() },
                None = new[] { ComponentType.ReadOnly<StorageCompanyData>(), ComponentType.ReadOnly<ExtractorCompanyData>() },
            });
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        // Nothing to undo: companies already created are ordinary companies.
        public override void Release() { market.SkipIdleIndustry(CapabilityName, false); }

        protected override void ForgetCity()
        {
            vacantSince.Clear(); lastCalled.Clear(); pending.Clear(); recentEntries.Clear();
            calls = created = settled = refused = 0;
        }

        // The timers go; receipts still awaited and the day's count of entries stay.
        protected override void SwitchedOff() { vacantSince.Clear(); lastCalled.Clear(); }

        public void SetDefaults(Context context) => ForgetCity();

        private void WriteTimes<TWriter>(TWriter writer, Dictionary<Entity, uint> times) where TWriter : IWriter
        {
            var em = EntityManager;
            var live = times.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(live.Count);
            foreach (var kv in live) { writer.Write(kv.Key); writer.Write(kv.Value); }
        }

        private static void ReadTimes<TReader>(TReader reader, Dictionary<Entity, uint> times) where TReader : IReader
        {
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity building);
                reader.Read(out uint frame);
                if (building != Entity.Null) times[building] = frame;
            }
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            writer.Write(SaveFormat);
            WriteTimes(writer, vacantSince);
            WriteTimes(writer, lastCalled);
            writer.Write(recentEntries.Count);
            foreach (uint frame in recentEntries) writer.Write(frame);
            var awaited = pending.Where(kv => em.Exists(kv.Key) && em.Exists(kv.Value.Site)).ToList();
            writer.Write(awaited.Count);
            foreach (var kv in awaited) { writer.Write(kv.Key); writer.Write(kv.Value.Site); writer.Write(kv.Value.Frame); }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            ForgetCity();
            reader.Read(out int format);
            if (!KnownFormat(CapabilityName, format, SaveFormat)) return;
            ReadTimes(reader, vacantSince);
            ReadTimes(reader, lastCalled);
            reader.Read(out int entries);
            for (int i = 0; i < entries; i++) { reader.Read(out uint frame); recentEntries.Enqueue(frame); }
            reader.Read(out int awaited);
            for (int i = 0; i < awaited; i++)
            {
                reader.Read(out Entity company);
                reader.Read(out Entity site);
                reader.Read(out uint frame);
                if (company != Entity.Null) pending[company] = new Pending { Site = site, Frame = frame };
            }
            // With the capability off nothing keeps these current, so they are not kept.
            if (RequestedMode == CapabilityMode.Off) { ForgetCity(); return; }
            Mod.Log.Info($"company-entry read {vacantSince.Count} empty premises' timers and {pending.Count} awaited receipts from the save (format {format})");
        }

        public override void Maintain()
        {
            // While companies are created or their receipts awaited, the game's
            // industrial search must leave them alone.
            market.SkipIdleIndustry(CapabilityName, Mode == CapabilityMode.Apply || pending.Count > 0);
            if (pending.Count == 0) return;
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            foreach (var entry in pending.ToList())
            {
                var company = entry.Key;
                if (unchecked(frame - entry.Value.Frame) < 64) continue;
                if (!em.Exists(company)) { pending.Remove(company); continue; }
                var property = em.HasComponent<PropertyRenter>(company) ? em.GetComponentData<PropertyRenter>(company).m_Property : Entity.Null;
                if (property == entry.Value.Site) { settled++; pending.Remove(company); continue; }
                if (property == Entity.Null && em.HasComponent<PropertySeeker>(company))
                {
                    em.SetComponentEnabled<PropertySeeker>(company, true);
                    refused++;
                    Mod.Log.Info($"company-entry receipt company={GameReads.Id(company)} site={GameReads.Id(entry.Value.Site)} result=refused, handed to the game's property search");
                }
                pending.Remove(company);
            }
        }

        public override void Run(bool apply)
        {
            // With no premises free now there is nothing to call for, and no reason to
            // wait for the game's jobs or read the company records.
            if (market.FreePremisesNow() == 0)
            {
                vacantSince.Clear(); lastCalled.Clear();
                return;
            }
            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            var view = market.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
            var free = new HashSet<Entity>(view.Free.Select(s => s.Building));
            foreach (var gone in vacantSince.Keys.Where(b => !free.Contains(b)).ToList()) vacantSince.Remove(gone);
            foreach (var gone in lastCalled.Keys.Where(b => !free.Contains(b)).ToList()) lastCalled.Remove(gone);
            foreach (var b in free) if (!vacantSince.ContainsKey(b)) vacantSince[b] = frame;

            uint wait = (uint)(Math.Max(0.01f, Mod.Settings?.EntryVacantDays ?? 0.25f) * GameReads.FramesPerDay);
            int perDay = Math.Max(1, Mod.Settings?.EntriesPerDay ?? 4);
            while (recentEntries.Count > 0 && unchecked(frame - recentEntries.Peek()) > GameReads.FramesPerDay) recentEntries.Dequeue();
            var reserved = new HashSet<Entity>(pending.Values.Select(p => p.Site));

            int considered = 0;
            foreach (var site in view.Free)
            {
                if (reserved.Contains(site.Building)) continue;
                if (!CompanyEntry.VacantLongEnough(frame, vacantSince[site.Building], wait)) continue;
                // Each site is considered at most once per waiting period.
                if (lastCalled.TryGetValue(site.Building, out uint last) && unchecked(frame - last) < wait) continue;
                // A few sites at a run; the rest come up at the next, 256 frames on.
                if (++considered > MaxSitesPerRun) break;
                lastCalled[site.Building] = frame;

                var candidates = new List<(BusinessSiteMarket.Seeker seeker, BusinessBook.Explained quote)>();
                foreach (var seeker in market.Entrants(view))
                {
                    if (!BusinessSiteMarket.Allows(site.Property, seeker)) continue;
                    if (market.TryQuote(view, seeker, site.Place, out var q)) candidates.Add((seeker, q));
                }
                // Where the quote follows the game's accounts, a company is only brought in
                // if it would have money left after rent, not merely do better than its kind.
                int best = CompanyEntry.Best(candidates.Select(c => (c.quote.Decision,
                    (c.quote.ProfileSource == "same type" || c.quote.ProfileSource == "same product") && (!c.quote.Basis.HasValue || c.quote.Quote.Margin > 0))).ToList());
                if (best < 0)
                {
                    Mod.Log.Info($"company-entry site={GameReads.Id(site.Building)} empty {(frame - vacantSince[site.Building]) / (double)GameReads.FramesPerDay:F2} days: no type the city has would do better there than its kind does now ({candidates.Count} compatible types)");
                    continue;
                }
                var (chosen, quote) = candidates[best];
                calls++;
                var output = chosen.Process.m_Output.m_Resource;
                int citywide = CitywideDemand(output, chosen.Commercial);
                bool capped = recentEntries.Count >= perDay;
                Mod.Log.Info($"company-entry site={GameReads.Id(site.Building)} calls for {(chosen.Commercial ? "shop" : "company")} {output} " +
                             (quote.Basis.HasValue ? $"(left after rent {quote.Quote.Margin:F0}; its kind's usual {quote.TypicalMargin:F0}; revenue"
                                                   : $"(advantage {quote.Advantage:F0} over its kind's usual {quote.TypicalMargin:F0}; revenue") + $" {quote.Quote.Revenue:F0}, inputs {quote.Quote.InputCost:F0}, wages {quote.Quote.Wages:F0}, rent {quote.Quote.Rent:F0}" +
                             (quote.Staff != null ? $"; projected staff {quote.Staff.Filled.Total:F1} of {quote.Staff.Jobs} jobs, {quote.Staff.Filled.CommuterTotal:F1} from outside" : "") +
                             (quote.Basis.HasValue ? $"; by the game's accounts: {quote.Basis.Value.Units:F0} units a day of {quote.Basis.Value.Capacity:F0} it could do" +
                                 (quote.Basis.Value.Shop ? $" at price factor {quote.Basis.Value.PriceFactor:F2}" : "") +
                                 $", seller add-on {quote.Basis.Value.InputAddOnPerUnit:F1} a unit, upkeep {quote.Quote.Upkeep:F0}, fees {quote.Quote.Fees:F0}, tax {quote.Quote.Tax:F0}" : "") + "); " +
                             $"citywide demand for {output}: {citywide}; {(apply ? (capped ? "daily cap reached, waiting" : "creating it") : "observe only")}");
                if (!apply || capped) continue;
                var archetype = em.GetComponentData<ArchetypeData>(chosen.Prefab).m_Archetype;
                Entity company;
                using (var made = em.CreateEntity(archetype, 1, Allocator.Temp)) company = made[0];
                em.SetComponentData(company, new PrefabRef { m_Prefab = chosen.Prefab });
                if (em.HasComponent<PropertySeeker>(company)) em.SetComponentEnabled<PropertySeeker>(company, false);
                var queue = processing.GetRentActionQueue(out var deps);
                deps.Complete();
                queue.Enqueue(new RentAction { m_Property = site.Building, m_Renter = company });
                pending[company] = new Pending { Site = site.Building, Frame = frame };
                recentEntries.Enqueue(frame);
                created++;
                check.NotePlacement(company, site.Building, quote, output, chosen.Commercial, "company-entry");
            }
            if (unchecked(frame - lastSummary) >= 16384)
            {
                lastSummary = frame;
                Mod.Log.Info($"company-entry status mode={Mode}: {view.Free.Count} free premises, {vacantSince.Count(v => CompanyEntry.VacantLongEnough(frame, v.Value, wait))} empty long enough; " +
                             $"calls {calls}, created {created}, settled {settled}, refused {refused}, pending {pending.Count}");
            }
        }

        private int CitywideDemand(Resource output, bool commercial)
        {
            int index = EconomyUtils.GetResourceIndex(output);
            if (index < 0) return 0;
            JobHandle deps;
            var demands = commercial ? commercialDemand.GetResourceDemands(out deps) : industrialDemand.GetResourceDemands(out deps);
            deps.Complete();
            return index < demands.Length ? demands[index] : 0;
        }
    }
}
