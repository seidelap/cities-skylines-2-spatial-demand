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
    // from the game's formulas for a business type in a building type.
    //
    // Who would fill the jobs. A job seeker in the game ranks workplaces by route cost
    // plus a large penalty for how full a workplace already is, so the emptiest fill
    // first and workplaces end up about equally full at each job level. A new workplace
    // is therefore expected to hold the city's share of filled jobs at each level, once
    // its own jobs and these sources of workers are counted in:
    //   - people working at that level now, and residents out of work;
    //   - newcomers, as many as the free homes in the city can take, with the
    //     education of the residents who work or look for work now;
    //   - people working below their education, who the game lets look for a better
    //     job only while more than 100 such jobs are free; nobody changes to a job of
    //     the same level because it is nearer;
    //   - commuters, for the top three levels, up to the room the game's limit leaves.
    // The share is tilted by how reachable workers are from the street (the game's own
    // per-street figure). The game's route search for each seeker is not repeated. It
    // never writes to the game.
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
            // Workers the projection counted on from each new source, across the city.
            public double OutOfWork, Newcomers, MovingUp;
        }

        private EntityQuery jobless, freePlaces, providers, commuters, workers, homesOnMarket, housed;
        private uint lastCensus = uint.MaxValue;
        // The game's own threshold: a worker looks for a better job only with more than
        // this many free jobs between the level held and the worker's education.
        private const int BetterJobsNeeded = 100;
        private ResourceSystem resourceSystem = null!;
        private readonly Dictionary<(Entity, Entity, Entity, int), Projection?> cache = new Dictionary<(Entity, Entity, Entity, int), Projection?>();

        public readonly double[] Pool = new double[Staffing.Levels];
        public readonly double[] FreeJobs = new double[Staffing.Levels];
        // People in work now, by the level of the job they hold.
        public readonly double[] Employed = new double[Staffing.Levels];
        // Expected newcomers looking for work, by education.
        public readonly double[] Newcomers = new double[Staffing.Levels];
        // People working below their education: by their education, and by the level
        // of the job they hold now.
        public readonly double[] MovingUp = new double[Staffing.Levels];
        public readonly double[] MovingUpFrom = new double[Staffing.Levels];
        public int FreeHomes { get; private set; }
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
            homesOnMarket = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<ResidentialProperty>(), ComponentType.ReadOnly<PropertyOnMarket>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Renter>() },
                None = new[] { ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>(), ComponentType.ReadOnly<Game.Objects.UnderConstruction>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            housed = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>() },
                None = new[] { ComponentType.ReadOnly<TouristHousehold>(), ComponentType.ReadOnly<CommuterHousehold>(), ComponentType.ReadOnly<MovingAway>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            workers = GetEntityQuery(ComponentType.ReadOnly<Worker>(), ComponentType.Exclude<Deleted>());
            Enabled = false;
        }

        protected override void OnUpdate() { }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            cache.Clear();
            RefreshedFrame = 0;
            lastCensus = uint.MaxValue;
        }

        // Reads the labour market as it stands. Call after completing jobs.
        public void Refresh(uint frame)
        {
            var em = EntityManager;
            cache.Clear();
            Array.Clear(Pool, 0, Pool.Length);
            Array.Clear(FreeJobs, 0, FreeJobs.Length);
            // Who works where is read less often than the rest: it walks every employee.
            bool census = lastCensus == uint.MaxValue || unchecked(frame - lastCensus) >= 4096;
            var residentsByEducation = new double[Staffing.Levels];
            if (census)
            {
                lastCensus = frame;
                Array.Clear(Employed, 0, Employed.Length);
                Array.Clear(MovingUp, 0, MovingUp.Length);
                Array.Clear(MovingUpFrom, 0, MovingUpFrom.Length);
            }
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
                    if (census && em.HasBuffer<Employee>(place))
                        foreach (var employee in em.GetBuffer<Employee>(place, true))
                        {
                            int held = Math.Min(Staffing.Levels - 1, (int)employee.m_Level);
                            Employed[held]++;
                            if (!em.HasComponent<Citizen>(employee.m_Worker)) continue;
                            int education = Math.Min(Staffing.Levels - 1, Math.Max(0, em.GetComponentData<Citizen>(employee.m_Worker).GetEducationLevel()));
                            if (education > held) { MovingUp[education]++; MovingUpFrom[held]++; }
                            bool commuter = em.HasComponent<HouseholdMember>(employee.m_Worker) &&
                                            em.HasComponent<CommuterHousehold>(em.GetComponentData<HouseholdMember>(employee.m_Worker).m_Household);
                            if (!commuter) residentsByEducation[education]++;
                        }
                    var site = em.HasComponent<PropertyRenter>(place) ? em.GetComponentData<PropertyRenter>(place).m_Property : place;
                    if (site == Entity.Null || !em.HasComponent<Building>(site)) continue;
                    var building = em.GetComponentData<Building>(site);
                    if (!RawReach(building.m_RoadEdge, building.m_CurvePosition, out double l, out double h)) continue;
                    low += l; high += h; n++;
                }
            Workplaces = n;
            AverageReachLow = n > 0 ? low / n : 0;
            AverageReachHigh = n > 0 ? high / n : 0;

            if (census)
            {
                // Newcomers: each free home brings the workers an occupied home has now,
                // with the education of today's working residents.
                int free = 0;
                using (var homes = homesOnMarket.ToEntityArray(Allocator.Temp))
                    foreach (var home in homes)
                    {
                        var prefab = em.GetComponentData<PrefabRef>(home).m_Prefab;
                        if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                        int taken = 0;
                        foreach (var r in em.GetBuffer<Renter>(home, true)) if (em.HasComponent<Household>(r.m_Renter)) taken++;
                        free += Math.Max(0, em.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential) - taken);
                    }
                FreeHomes = free;
                double labour = 0;
                for (int i = 0; i < Staffing.Levels; i++) { residentsByEducation[i] += Pool[i]; labour += residentsByEducation[i]; }
                int occupied = housed.CalculateEntityCount();
                double perHome = occupied > 0 ? labour / occupied : 0;
                for (int i = 0; i < Staffing.Levels; i++) Newcomers[i] = labour > 0 ? free * perHome * residentsByEducation[i] / labour : 0;
            }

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
                // The supply at each level is everyone who works there or would come to
                // it from one of the sources above; the competition is every job at that
                // level, filled or free.
                var supply = new double[Staffing.Levels];
                var jobsElsewhere = new double[Staffing.Levels];
                // Whose search for a better job the game would allow, by education.
                double betterJobs = 0, movers = 0, moversAll = 0;
                var open = new bool[Staffing.Levels];
                for (int i = 0; i < Staffing.Levels; i++)
                {
                    betterJobs += FreeJobs[i] + p.JobsByLevel[i];
                    open[i] = betterJobs > BetterJobsNeeded;
                    moversAll += MovingUp[i];
                    if (open[i]) movers += MovingUp[i];
                }
                double leaving = moversAll > 0 ? movers / moversAll : 0;
                for (int i = 0; i < Staffing.Levels; i++)
                {
                    supply[i] = Math.Max(0, Pool[i] + Newcomers[i] + Employed[i] + (open[i] ? MovingUp[i] : 0) - leaving * MovingUpFrom[i]);
                    jobsElsewhere[i] = Employed[i] + FreeJobs[i];
                    p.OutOfWork += Pool[i]; p.Newcomers += Newcomers[i];
                }
                p.MovingUp = movers;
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
