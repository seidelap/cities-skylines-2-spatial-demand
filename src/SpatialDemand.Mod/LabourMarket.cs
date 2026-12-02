using System;
using System.Collections.Generic;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Shared read-only service: how a business that does not exist yet would be staffed,
    // by the game's own rules. Jobs, the mix of education levels, output and pay come
    // from the game's formulas for a business type in a building type. Who would fill
    // the jobs comes from the residents out of work by education, the free jobs at
    // existing workplaces, how reachable workers are from the street (the game's own
    // per-street figure), and the commuters the game would still let in. The game's
    // route search for each job seeker is not repeated. It never writes to the game.
    public partial class LabourMarket : GameSystemBase
    {
        public sealed class Projection
        {
            public int Level, FittingWorkers, Jobs, Workers, ProductionPerDay;
            public int[] JobsByLevel = new int[Staffing.Levels];
            public StaffingResult Filled = new StaffingResult();
            // Wages by job level, and as paid with commuters at their own rate.
            public double WageBill, WageBillPaid;
            public double ReachLow = 1, ReachHigh = 1;
        }

        private EntityQuery jobless, freePlaces, providers, commuters, workers;
        private ResourceSystem resourceSystem = null!;
        private readonly Dictionary<(Entity, Entity, Entity, int), Projection?> cache = new Dictionary<(Entity, Entity, Entity, int), Projection?>();

        public readonly double[] Pool = new double[Staffing.Levels];
        public readonly double[] FreeJobs = new double[Staffing.Levels];
        // People in work now, by the level of the job they hold.
        public readonly double[] Employed = new double[Staffing.Levels];
        public double CommuterRoom { get; private set; }
        public double AverageReachLow { get; private set; }
        public double AverageReachHigh { get; private set; }
        public int Workplaces { get; private set; }
        public uint RefreshedFrame { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            resourceSystem = World.GetOrCreateSystemManaged<ResourceSystem>();
            jobless = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<HouseholdMember>() },
                None = new[] { ComponentType.ReadOnly<Worker>(), ComponentType.ReadOnly<Game.Citizens.Student>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            freePlaces = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<FreeWorkplaces>() },
                None = new[] { ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            providers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<WorkProvider>() },
                None = new[] { ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            commuters = GetEntityQuery(ComponentType.ReadOnly<CommuterHousehold>(), ComponentType.Exclude<Deleted>());
            workers = GetEntityQuery(ComponentType.ReadOnly<Worker>(), ComponentType.Exclude<Deleted>());
            Enabled = false;
        }

        protected override void OnUpdate() { }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            cache.Clear();
            RefreshedFrame = 0;
        }

        // Reads the labour market as it stands. Call after completing jobs.
        public void Refresh(uint frame)
        {
            var em = EntityManager;
            cache.Clear();
            Array.Clear(Pool, 0, Pool.Length);
            Array.Clear(FreeJobs, 0, FreeJobs.Length);
            Array.Clear(Employed, 0, Employed.Length);
            using (var people = jobless.ToEntityArray(Allocator.Temp))
                foreach (var person in people)
                {
                    var citizen = em.GetComponentData<Citizen>(person);
                    if (citizen.GetAge() != CitizenAge.Adult) continue;
                    var household = em.GetComponentData<HouseholdMember>(person).m_Household;
                    if (household == Entity.Null || !em.HasComponent<PropertyRenter>(household)) continue;
                    if (em.HasComponent<TouristHousehold>(household) || em.HasComponent<CommuterHousehold>(household) || em.HasComponent<MovingAway>(household)) continue;
                    int education = Math.Min(Staffing.Levels - 1, Math.Max(0, citizen.GetEducationLevel()));
                    Pool[education]++;
                }
            using (var places = freePlaces.ToComponentDataArray<FreeWorkplaces>(Allocator.Temp))
                foreach (var free in places)
                {
                    FreeJobs[0] += free.m_Uneducated; FreeJobs[1] += free.m_PoorlyEducated; FreeJobs[2] += free.m_Educated;
                    FreeJobs[3] += free.m_WellEducated; FreeJobs[4] += free.m_HighlyEducated;
                }
            double low = 0, high = 0; int n = 0;
            using (var places = providers.ToEntityArray(Allocator.Temp))
                foreach (var place in places)
                {
                    if (em.HasBuffer<Employee>(place))
                        foreach (var employee in em.GetBuffer<Employee>(place, true))
                            Employed[Math.Min(Staffing.Levels - 1, (int)employee.m_Level)]++;
                    var site = em.HasComponent<PropertyRenter>(place) ? em.GetComponentData<PropertyRenter>(place).m_Property : place;
                    if (site == Entity.Null || !em.HasComponent<Building>(site)) continue;
                    var building = em.GetComponentData<Building>(site);
                    if (!RawReach(building.m_RoadEdge, building.m_CurvePosition, out double l, out double h)) continue;
                    low += l; high += h; n++;
                }
            Workplaces = n;
            AverageReachLow = n > 0 ? low / n : 0;
            AverageReachHigh = n > 0 ? high / n : 0;

            // The game lets commuters in while commuter households times its ratio limit
            // are fewer than the people in work.
            CommuterRoom = 0;
            var demand = GetEntityQuery(ComponentType.ReadOnly<DemandParameterData>());
            if (!demand.IsEmptyIgnoreFilter)
            {
                int limit = demand.GetSingleton<DemandParameterData>().m_CommuterWorkerRatioLimit;
                if (limit > 0) CommuterRoom = Math.Max(0, workers.CalculateEntityCount() / (double)limit - commuters.CalculateEntityCount());
            }
            RefreshedFrame = frame;
        }

        // The game's per-street figures for how reachable less educated and educated
        // residents are over the road network.
        private bool RawReach(Entity edge, float curvePosition, out double low, out double high)
        {
            low = high = 0;
            var em = EntityManager;
            if (edge == Entity.Null || !em.HasBuffer<ResourceAvailability>(edge)) return false;
            var availability = em.GetBuffer<ResourceAvailability>(edge, true);
            low = NetUtils.GetAvailability(availability, AvailableResource.UneducatedCitizens, curvePosition);
            high = NetUtils.GetAvailability(availability, AvailableResource.EducatedCitizens, curvePosition);
            return true;
        }

        // Reach from a street relative to the city's existing workplaces: 1 is average.
        public void Reach(Entity edge, float curvePosition, out double low, out double high)
        {
            low = high = 1;
            if (!RawReach(edge, curvePosition, out double l, out double h)) return;
            if (AverageReachLow > 0) low = Math.Min(4, Math.Max(0.25, l / AverageReachLow));
            if (AverageReachHigh > 0) high = Math.Min(4, Math.Max(0.25, h / AverageReachHigh));
        }

        // Jobs a business type starts with in a building: the game's rule when a company
        // moves in.
        public static int StartingJobs(WorkplaceData workplace, int fittingWorkers)
        {
            int wanted = workplace.m_MaxWorkers > 0 ? Math.Min(workplace.m_MaxWorkers, fittingWorkers) : fittingWorkers;
            return Math.Max(wanted, 2 * fittingWorkers / 3);
        }

        public static int LevelOf(EntityManager em, Entity buildingPrefab) =>
            buildingPrefab != Entity.Null && em.HasComponent<SpawnableBuildingData>(buildingPrefab)
                ? Math.Max(1, (int)em.GetComponentData<SpawnableBuildingData>(buildingPrefab).m_Level) : 1;

        // Workers a business type fits in a building, by the game's formula.
        public int FittingWorkers(Entity companyPrefab, IndustrialProcessData process, bool commercial, Entity buildingPrefab)
        {
            var em = EntityManager;
            if (buildingPrefab == Entity.Null || !em.HasComponent<BuildingData>(buildingPrefab) || !em.HasComponent<BuildingPropertyData>(buildingPrefab)) return 0;
            var building = em.GetComponentData<BuildingData>(buildingPrefab);
            var property = em.GetComponentData<BuildingPropertyData>(buildingPrefab);
            int level = LevelOf(em, buildingPrefab);
            return commercial && em.HasComponent<ServiceCompanyData>(companyPrefab)
                ? CompanyUtils.GetCommercialMaxFittingWorkers(building, property, level, em.GetComponentData<ServiceCompanyData>(companyPrefab))
                : CompanyUtils.GetIndustrialAndOfficeFittingWorkers(building, property, level, process);
        }

        // Units of output per day for a number of workers, at full building efficiency.
        public int ProductionAt(Entity companyPrefab, IndustrialProcessData process, bool commercial, int workerCount, int level, EconomyParameterData economy)
        {
            var em = EntityManager;
            if (workerCount <= 0 || !em.HasComponent<WorkplaceData>(companyPrefab)) return 0;
            var output = resourceSystem.GetPrefabs()[process.m_Output.m_Resource];
            if (output == Entity.Null || !em.HasComponent<ResourceData>(output)) return 0;
            return EconomyUtils.GetCompanyProductionPerDay(1f, workerCount, level, !commercial, em.GetComponentData<WorkplaceData>(companyPrefab),
                process, em.GetComponentData<ResourceData>(output), ref economy);
        }

        // Expected staffing, output and pay for a business type opening in a building on
        // a street. Null where the game's data for either is missing.
        public Projection? Project(Entity companyPrefab, IndustrialProcessData process, bool commercial, Entity buildingPrefab,
            Entity edge, float curvePosition, EconomyParameterData economy)
        {
            var key = (companyPrefab, buildingPrefab, edge, (int)Math.Round(curvePosition * 8));
            if (cache.TryGetValue(key, out var known)) return known;
            var em = EntityManager;
            Projection? result = null;
            int fitting = em.HasComponent<WorkplaceData>(companyPrefab) ? FittingWorkers(companyPrefab, process, commercial, buildingPrefab) : 0;
            if (fitting > 0)
            {
                var workplace = em.GetComponentData<WorkplaceData>(companyPrefab);
                var p = new Projection { Level = LevelOf(em, buildingPrefab), FittingWorkers = fitting, Jobs = StartingJobs(workplace, fitting) };
                var mix = EconomyUtils.CalculateNumberOfWorkplaces(p.Jobs, workplace.m_Complexity, p.Level);
                for (int i = 0; i < Staffing.Levels; i++) p.JobsByLevel[i] = mix[i];
                Reach(edge, curvePosition, out double low, out double high);
                p.ReachLow = low; p.ReachHigh = high;
                // A day or so in, a new workplace holds about the share of its jobs that
                // the city's workplaces hold of theirs: the game's job search evens out
                // how full workplaces are, and new residents keep arriving. So the supply
                // is everyone working at a level or out of work with that education, and
                // the competition is every job at that level, filled or free. Counting
                // only people out of work at the moment predicted almost no staff.
                var supply = new double[Staffing.Levels];
                var jobsElsewhere = new double[Staffing.Levels];
                for (int i = 0; i < Staffing.Levels; i++) { supply[i] = Pool[i] + Employed[i]; jobsElsewhere[i] = Employed[i] + FreeJobs[i]; }
                p.Filled = Staffing.Fill(new StaffingInputs
                {
                    Jobs = p.JobsByLevel, Pool = supply, CompetingJobs = jobsElsewhere, CommuterRoom = CommuterRoom,
                    // The game counts education 0 and 1 as less educated, 2 and above as educated.
                    Reach = new[] { low, low, high, high, high },
                });
                p.Workers = (int)Math.Round(p.Filled.Total);
                p.ProductionPerDay = ProductionAt(companyPrefab, process, commercial, p.Workers, p.Level, economy);
                var wages = new int[Staffing.Levels];
                for (int i = 0; i < Staffing.Levels; i++) wages[i] = economy.GetWage(i);
                p.WageBill = Staffing.WageBill(p.Filled, wages);
                p.WageBillPaid = Staffing.WageBill(p.Filled, wages, economy.m_CommuterWageMultiplier);
                result = p;
            }
            cache[key] = result;
            return result;
        }
    }
}
