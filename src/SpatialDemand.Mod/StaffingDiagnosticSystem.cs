using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Diagnostic for the staffing projection, on whenever the projection is set to
    // Observe or Apply. About four times a game day it logs the labour market it sees,
    // checks the game's staffing formulas against what the game itself recorded for
    // the companies that exist, and shows for a few free premises which business type
    // comes out best with and without the projection. It never changes the game.
    public partial class StaffingDiagnosticSystem : GameSystemBase
    {
        private BusinessSiteMarket market = null!;
        private SimulationSystem simulation = null!;
        private EntityQuery templates;
        private uint lastLog = uint.MaxValue;
        private bool stopped;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 4096;

        protected override void OnCreate()
        {
            base.OnCreate();
            market = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            templates = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ArchetypeData>(), ComponentType.ReadOnly<IndustrialProcessData>() },
                Any = new[] { ComponentType.ReadOnly<CommercialCompanyData>(), ComponentType.ReadOnly<IndustrialCompanyData>() },
                None = new[] { ComponentType.ReadOnly<StorageCompanyData>(), ComponentType.ReadOnly<ExtractorCompanyData>() },
            });
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            lastLog = uint.MaxValue;
        }

        protected override void OnUpdate()
        {
            long started = Timing.Start();
            try { Work(); }
            finally { Timing.Stop("staffing diagnostic", started); }
        }

        private void Work()
        {
            if (stopped || Mod.Settings?.PredictionCheck != DiagnosticMode.Observe) return;
            uint frame = simulation.frameIndex;
            if (lastLog != uint.MaxValue && unchecked(frame - lastLog) < 65536) return;
            lastLog = frame;
            try { Report(frame); }
            catch (Exception error)
            {
                stopped = true;
                Mod.Log.Error(error, "staffing diagnostic stopped for this session; quotes are unaffected");
            }
        }

        private static string Levels(double[] values) => string.Join("/", values.Select(v => v.ToString("F0")));
        private static string Levels(int[] values) => string.Join("/", values);

        private void Report(uint frame)
        {
            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            var view = market.Build(frame, Mod.Settings?.NearbyRadiusMetres ?? 500, economy);
            var book = market.Book;
            if (!book.StaffingReady) return;
            var labour = book.Labour;

            Mod.Log.Info($"staffing mode={BusinessBook.StaffingMode}: residents out of work by education {Levels(labour.Pool)}, in work by job level {Levels(labour.Employed)}, free jobs by level {Levels(labour.FreeJobs)}, " +
                         $"{labour.FreeHomes} free homes bringing newcomers by education {Levels(labour.Newcomers)}, working below their education {Levels(labour.MovingUp)}, " +
                         $"room for {labour.CommuterRoom:F0} more commuters; {labour.Workplaces} workplaces, average worker reach {labour.AverageReachLow:F2} less educated, {labour.AverageReachHigh:F2} educated");

            // The game's formulas against the game's own records for existing companies.
            double recordedWages = 0, formulaWages = 0, recordedIncome = 0, fullIncome = 0;
            int companies = 0, staff = 0, jobs = 0, fitting = 0, starting = 0;
            var examples = new List<string>();
            foreach (var r in book.Records)
            {
                if (!r.HasStatistics || !em.HasComponent<WorkplaceData>(r.Prefab)) continue;
                var workplace = em.GetComponentData<WorkplaceData>(r.Prefab);
                int level = Math.Max(1, r.Level);
                int wages = EconomyUtils.CalculateTotalWage(r.Workers, workplace.m_Complexity, level, economy);
                int production = labour.ProductionAt(r.Prefab, r.Process, r.Commercial, r.Workers, level, economy);
                double income = production * (r.Commercial ? book.MarketPrice(r.Output) : book.Price(r.Output));
                int fits = labour.FittingWorkers(r.Prefab, r.Process, r.Commercial, r.BuildingPrefab);
                int start = LabourMarket.StartingJobs(workplace, fits);
                companies++; staff += r.Workers; jobs += r.MaxWorkers; fitting += fits; starting += start;
                recordedWages += r.Wages; formulaWages += wages; recordedIncome += r.Income; fullIncome += income;
                if (examples.Count < 3)
                    examples.Add($"{(r.Commercial ? "shop" : "company")} {r.Output}: {r.Workers} staff of {r.MaxWorkers} jobs (building fits {fits}, a new one would start with {start}); " +
                                 $"wages recorded {r.Wages:F0}, by formula {wages}; income recorded {r.Income:F0}, at full efficiency {income:F0}");
            }
            Mod.Log.Info($"staffing check on {companies} companies: {staff} staff in {jobs} jobs (buildings fit {fitting}; new companies would start with {starting}); " +
                         $"wages recorded {recordedWages:F0}, by the staffing formula {formulaWages:F0}; income recorded {recordedIncome:F0}, by the output formula at full building efficiency {fullIncome:F0}");
            foreach (var line in examples) Mod.Log.Info("  " + line);

            // Which type a free premise calls for, with and without the projection.
            using var types = templates.ToEntityArray(Allocator.Temp);
            foreach (var site in view.Free.Take(4))
            {
                BusinessBook.Explained usual = default, projected = default;
                Resource usualType = Resource.NoResource, projectedType = Resource.NoResource;
                double bestUsual = double.NegativeInfinity, bestProjected = double.NegativeInfinity;
                int compatible = 0;
                foreach (var template in types)
                {
                    var seeker = new BusinessSiteMarket.Seeker
                    {
                        Company = Entity.Null, Prefab = template,
                        Process = em.GetComponentData<IndustrialProcessData>(template),
                        Commercial = em.HasComponent<CommercialCompanyData>(template),
                    };
                    if (!BusinessSiteMarket.Allows(site.Property, seeker)) continue;
                    if (!market.TryQuote(view, seeker, site.Place, out var a, staffing: false, ledger: false)) continue;
                    if (a.ProfileSource != "same type" && a.ProfileSource != "same product") continue;
                    compatible++;
                    if (a.Advantage > bestUsual) { bestUsual = a.Advantage; usual = a; usualType = seeker.Process.m_Output.m_Resource; }
                    if (market.TryQuote(view, seeker, site.Place, out var b, staffing: true, ledger: false) && b.Staff != null && b.Advantage > bestProjected)
                    {
                        bestProjected = b.Advantage; projected = b; projectedType = seeker.Process.m_Output.m_Resource;
                    }
                }
                if (compatible == 0)
                {
                    Mod.Log.Info($"staffing site={GameReads.Id(site.Building)}: no type the city has fits this premise");
                    continue;
                }
                string staffed = projected.Staff == null ? "no projection" :
                    $"{projectedType} advantage {projected.Advantage:F0} (staff {projected.Staff.Filled.Total:F1} of {projected.Staff.Jobs} jobs by level {Levels(projected.Staff.JobsByLevel)}, " +
                    $"{projected.Staff.Filled.CommuterTotal:F1} from outside, worker reach {projected.Staff.ReachLow:F2}/{projected.Staff.ReachHigh:F2}; " +
                    $"revenue {projected.Quote.Revenue:F0}, inputs {projected.Quote.InputCost:F0}, wages {projected.Quote.Wages:F0}, rent {projected.Quote.Rent:F0}; its kind now {projected.TypicalMargin:F0})";
                Mod.Log.Info($"staffing site={GameReads.Id(site.Building)} of {compatible} types: by usual figures {usualType} advantage {usual.Advantage:F0} " +
                             $"(revenue {usual.Quote.Revenue:F0}, inputs {usual.Quote.InputCost:F0}, wages {usual.Quote.Wages:F0}, rent {usual.Quote.Rent:F0}); by projected staffing {staffed}");
            }
        }
    }
}
