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
using Transform = Game.Objects.Transform;

namespace SpatialDemand.Mod
{
    // Capability: business move-out by fit. The game removes a company once its worth
    // (money and stock) has stayed below a fixed -5,000,000 for a quarter day. Here
    // that limit is the company's own prospects instead: a year of the profit it is
    // expected to make where it is, or of the profit it has made, whichever is more,
    // shrunk by how poor a fit it is compared with the best type the city has that
    // could be there. A company the mod cannot quote (a warehouse, an extractor, a
    // type with no company to go by) keeps the game's own limit, checked here. The
    // company leaves the game's own way; its premises go on the market, where business
    // type by site and company entry can fill them.
    //
    // Observe logs the companies that would leave. Apply makes them leave and switches
    // off the game's own -5,000,000 rule; Release switches it back on. Each company's
    // rolling year of profit and how long it has been below its limit are saved with
    // the city.
    public partial class CompanyExitSystem : CapabilitySystem, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        // The game checks each company 16 times a day.
        private const int ChecksPerDay = 16;
        // As the game: a quarter day below the limit.
        private const uint BelowFrames = 65536;
        // At most this many companies leave in one round of checks (a sixteenth of a day).
        private const int MaxExitsPerCheck = 4;
        private const double GameLimit = -5000000;

        private struct Rolling { public double Year; public uint Frame; }

        private BusinessSiteMarket market = null!;
        private SimulationSystem simulation = null!;
        private ResourceSystem resourceSystem = null!;
        private EntityQuery companies, economyQuery;
        private readonly Dictionary<Entity, Rolling> rolling = new Dictionary<Entity, Rolling>();
        private readonly Dictionary<Entity, uint> belowSince = new Dictionary<Entity, uint>();
        private uint lastRollFrame = uint.MaxValue, lastSummary;
        private int? gameLimit;
        private long exits, wouldExit, judged, unjudged, belowNow;

        protected override string CapabilityName => "company-exit";
        protected override CapabilityMode RequestedMode => Mod.Settings?.CompanyExit ?? CapabilityMode.Off;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 1024;

        protected override void OnCreate()
        {
            base.OnCreate();
            market = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            resourceSystem = World.GetOrCreateSystemManaged<ResourceSystem>();
            companies = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Resources>() },
                None = new[] { ComponentType.ReadOnly<MovingAway>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Created>() },
            });
            economyQuery = GetEntityQuery(ComponentType.ReadWrite<EconomyParameterData>());
        }

        protected override void ForgetCity()
        {
            rolling.Clear(); belowSince.Clear();
            lastRollFrame = uint.MaxValue;
            exits = wouldExit = judged = unjudged = belowNow = 0;
            slice = 0; exitsThisRound = 0; belowThisRound = 0;
        }
        protected override void SwitchedOff() => ForgetCity();

        public void SetDefaults(Context context) { rolling.Clear(); belowSince.Clear(); }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            var live = rolling.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(SaveFormat);
            writer.Write(live.Count);
            foreach (var kv in live) { writer.Write(kv.Key); writer.Write(kv.Value.Year); writer.Write(kv.Value.Frame); }
            var below = belowSince.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(below.Count);
            foreach (var kv in below) { writer.Write(kv.Key); writer.Write(kv.Value); }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            rolling.Clear(); belowSince.Clear();
            reader.Read(out int format);
            if (!KnownFormat(CapabilityName, format, SaveFormat)) return;
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity company); reader.Read(out double year); reader.Read(out uint frame);
                if (company != Entity.Null) rolling[company] = new Rolling { Year = year, Frame = frame };
            }
            reader.Read(out int below);
            for (int i = 0; i < below; i++)
            {
                reader.Read(out Entity company); reader.Read(out uint since);
                if (company != Entity.Null) belowSince[company] = since;
            }
            if (RequestedMode == CapabilityMode.Off) { rolling.Clear(); belowSince.Clear(); return; }
            Mod.Log.Info($"company-exit read {rolling.Count} companies' rolling year and {belowSince.Count} below their limit from the save (format {format})");
        }

        // The game's own rule is switched off while this one is in force.
        private void SetGameLimit(bool off)
        {
            if (economyQuery.IsEmptyIgnoreFilter) return;
            var economy = economyQuery.GetSingleton<EconomyParameterData>();
            if (off)
            {
                if (economy.m_CompanyBankruptcyLimit == int.MinValue) return;
                gameLimit = economy.m_CompanyBankruptcyLimit;
                economy.m_CompanyBankruptcyLimit = int.MinValue;
            }
            else
            {
                if (economy.m_CompanyBankruptcyLimit != int.MinValue) return;
                economy.m_CompanyBankruptcyLimit = gameLimit ?? (int)GameLimit;
                Mod.Log.Info($"company-exit released: the game's own limit of {economy.m_CompanyBankruptcyLimit} is back in force");
            }
            economyQuery.SetSingleton(economy);
        }

        public override void Release()
        {
            EntityManager.CompleteAllTrackedJobs();
            SetGameLimit(false);
        }

        public override void Maintain() { }

        // As the game does: each update looks at a sixteenth of the companies, picked by
        // their number, so every company is looked at 16 times a day and no update
        // looks at them all.
        private int slice, exitsThisRound;
        private long belowThisRound;

        public override void Run(bool apply)
        {
            uint frame = simulation.frameIndex;
            EntityManager.CompleteAllTrackedJobs();
            if (apply) SetGameLimit(true);
            var em = EntityManager;
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            BusinessSiteMarket.View? view = null;
            if (slice == 0)
            {
                exitsThisRound = 0; belowThisRound = 0;
                foreach (var gone in rolling.Keys.Where(c => !em.Exists(c) || em.HasComponent<Deleted>(c)).ToList()) rolling.Remove(gone);
                foreach (var gone in belowSince.Keys.Where(c => !em.Exists(c) || em.HasComponent<Deleted>(c)).ToList()) belowSince.Remove(gone);
                // Reading the market keeps the companies' accounts current once a round.
                view = market.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
            }
            var book = market.Book;

            // Each company's day by the game's accounts, as last read, into its rolling year.
            if (book.RefreshedFrame != lastRollFrame)
            {
                foreach (var r in book.Records)
                {
                    if (!r.HasLedger) continue;
                    double daily = r.Ledger.Margin;
                    if (double.IsNaN(daily)) continue;
                    bool first = !rolling.TryGetValue(r.Entity, out var before);
                    double days = first ? 0 : unchecked(book.RefreshedFrame - before.Frame) / (double)GameReads.FramesPerDay;
                    rolling[r.Entity] = new Rolling { Year = CompanyExit.Roll(before.Year, daily, days, first), Frame = book.RefreshedFrame };
                }
                lastRollFrame = book.RefreshedFrame;
            }

            var prefabs = resourceSystem.GetPrefabs();
            var resourceDatas = GetComponentLookup<ResourceData>(true);
            var layouts = GetBufferLookup<Game.Vehicles.LayoutElement>(true);
            var trucks = GetComponentLookup<Game.Vehicles.DeliveryTruck>(true);
            using (var entities = companies.ToEntityArray(Allocator.Temp))
                foreach (var company in entities)
                {
                    if (company.Index % ChecksPerDay != slice) continue;
                    var prefab = em.GetComponentData<PrefabRef>(company).m_Prefab;
                    if (!em.HasComponent<WorkplaceData>(prefab)) continue;
                    bool hasProcess = em.HasComponent<IndustrialProcessData>(prefab);
                    var process = hasProcess ? em.GetComponentData<IndustrialProcessData>(prefab) : default;
                    bool industrial = !em.HasComponent<ServiceAvailable>(company);
                    var resources = em.GetBuffer<Resources>(company, true);
                    int worth = em.HasBuffer<Game.Vehicles.OwnedVehicle>(company)
                        ? EconomyUtils.GetCompanyTotalWorth(industrial, process, resources, em.GetBuffer<Game.Vehicles.OwnedVehicle>(company, true), ref layouts, ref trucks, prefabs, ref resourceDatas)
                        : EconomyUtils.GetCompanyTotalWorth(industrial, process, resources, prefabs, ref resourceDatas);
                    // A limit is never above zero, so a company with worth to spare needs no quote.
                    if (worth >= 0) { belowSince.Remove(company); continue; }

                    var renting = em.GetComponentData<PropertyRenter>(company);
                    string how;
                    view ??= market.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
                    double limit = Limit(view, company, prefab, process, hasProcess, !industrial, renting, out how, out double expected, out double best, out double year);
                    if (worth >= limit) { belowSince.Remove(company); continue; }
                    belowThisRound++;
                    if (!belowSince.TryGetValue(company, out uint since)) { belowSince[company] = frame; continue; }
                    if (!CompanyExit.BelowLongEnough(frame, since, BelowFrames)) continue;
                    if (exitsThisRound >= MaxExitsPerCheck) continue;
                    exitsThisRound++;
                    string product = hasProcess ? process.m_Output.m_Resource.ToString() : "company";
                    Mod.Log.Info($"company-exit {(apply ? "moves out" : "would move out")} {(industrial ? "company" : "shop")} {product} company={GameReads.Id(company)} at site={GameReads.Id(renting.m_Property)}: " +
                                 $"worth {worth} below its limit {limit:F0} for {unchecked(frame - since) / (double)GameReads.FramesPerDay:F2} days ({how}; expected {expected:F0} a day, rolling year {year:F0}, best type there {best:F0} a day)");
                    if (apply)
                    {
                        em.AddComponent<MovingAway>(company);
                        belowSince.Remove(company);
                        rolling.Remove(company);
                        exits++;
                    }
                    else wouldExit++;
                }
            if (++slice >= ChecksPerDay) { slice = 0; belowNow = belowThisRound; }

            if (unchecked(frame - lastSummary) >= 16384)
            {
                lastSummary = frame;
                Mod.Log.Info($"company-exit status mode={Mode}: {companies.CalculateEntityCount()} companies, {belowNow} below their limit at the last full round; judged by fit {judged}, by the game's own limit {unjudged}; " +
                             $"moved out {exits}, would have moved out {wouldExit}");
            }
        }

        // The worth below which the company leaves, and how it was worked out.
        private double Limit(BusinessSiteMarket.View view, Entity company, Entity prefab, IndustrialProcessData process, bool hasProcess, bool commercial,
            PropertyRenter renting, out string how, out double expected, out double best, out double year)
        {
            var em = EntityManager;
            expected = double.NaN; best = double.NaN;
            year = rolling.TryGetValue(company, out var r) ? r.Year : double.NaN;
            var building = renting.m_Property;
            bool quotable = hasProcess && building != Entity.Null && em.Exists(building)
                && !em.HasComponent<Game.Companies.StorageCompany>(company) && !em.HasComponent<Game.Companies.ExtractorCompany>(company)
                && em.HasComponent<Building>(building) && em.HasComponent<Transform>(building);
            if (quotable)
            {
                var data = em.GetComponentData<Building>(building);
                var pos = em.GetComponentData<Transform>(building).m_Position;
                var buildingPrefab = em.GetComponentData<PrefabRef>(building).m_Prefab;
                var place = new BusinessBook.Place
                {
                    X = pos.x, Z = pos.z, Rent = renting.m_Rent, BuildingPrefab = buildingPrefab,
                    Edge = data.m_RoadEdge, CurvePos = data.m_CurvePosition, Building = building,
                };
                var self = new BusinessSiteMarket.Seeker { Company = company, Prefab = prefab, Process = process, Commercial = commercial };
                if (market.TryQuote(view, self, place, out var own) && Evidenced(own)) expected = own.Quote.Margin;
                if (em.HasComponent<BuildingPropertyData>(buildingPrefab))
                {
                    var property = em.GetComponentData<BuildingPropertyData>(buildingPrefab);
                    foreach (var entrant in market.Entrants(view))
                    {
                        if (!BusinessSiteMarket.Allows(property, entrant) || !market.TryQuote(view, entrant, place, out var q) || !Evidenced(q)) continue;
                        if (double.IsNaN(best) || q.Quote.Margin > best) best = q.Quote.Margin;
                    }
                }
            }
            // Without a quote there is no knowing what the company could expect there, so
            // it is held to the game's limit, whatever its record.
            if (double.IsNaN(expected))
            {
                unjudged++;
                how = "the game's own limit: no quote";
                return GameLimit;
            }
            judged++;
            how = $"fit {CompanyExit.Fit(Math.Max(double.IsNaN(expected) ? 0 : expected, (double.IsNaN(year) ? 0 : year) / CompanyExit.DaysPerYear), best):F2}";
            return CompanyExit.Limit(expected, year, best);
        }

        private static bool Evidenced(BusinessBook.Explained q) =>
            q.ProfileSource == "same type" || q.ProfileSource == "same product";
    }
}
