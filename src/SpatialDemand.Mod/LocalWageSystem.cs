using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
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
    // Capability: local wages. The game pays one citywide wage per job level, and reads
    // it inside compiled jobs (pay, household income, company wage bills, graduation),
    // which a mod cannot safely change. So pay here is the citywide wage plus a premium
    // per workplace: it steps up while the workplace has jobs it cannot fill from the
    // people living near it, and down while many people near it are out of work. The
    // premium is paid each check from the company to its workers' households, as real
    // money. The game's own income and wage-bill figures, and its job search, still see
    // the citywide wage; that limit is stated rather than hidden.
    //
    // Observe logs the premiums it would pay. Apply pays them. Release stops paying;
    // money already paid stays paid. The premium each workplace has reached is saved
    // with the city, so pay does not fall back to the citywide wage after a load.
    public partial class LocalWageSystem : CapabilitySystem, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        private EntityQuery workplaces, jobless;
        private SimulationSystem simulation = null!;
        private readonly Dictionary<Entity, double> premiums = new Dictionary<Entity, double>();
        private uint lastCheck = uint.MaxValue;
        private long paidTotal;

        // For the map view: the premium at each workplace, in Observe or Apply.
        internal IReadOnlyDictionary<Entity, double> Premiums => premiums;

        protected override string CapabilityName => "local-wages";
        protected override CapabilityMode RequestedMode => Mod.Settings?.LocalWages ?? CapabilityMode.Off;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 4096;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            workplaces = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<WorkProvider>(), ComponentType.ReadOnly<Employee>(),
                    ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<Resources>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            jobless = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<HouseholdMember>() },
                None = new[] { ComponentType.ReadOnly<Worker>(), ComponentType.ReadOnly<Game.Citizens.Student>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        public override void Release() { premiums.Clear(); lastCheck = uint.MaxValue; }
        protected override void ForgetCity() { premiums.Clear(); lastCheck = uint.MaxValue; }
        public override void Maintain() { }
        protected override void SwitchedOff() => ForgetCity();

        public void SetDefaults(Context context) => premiums.Clear();

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            var live = premiums.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(SaveFormat);
            writer.Write(lastCheck);
            writer.Write(live.Count);
            foreach (var kv in live) { writer.Write(kv.Key); writer.Write(kv.Value); }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            premiums.Clear();
            reader.Read(out int format);
            if (!KnownFormat(CapabilityName, format, SaveFormat)) return;
            reader.Read(out uint last);
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity company);
                reader.Read(out double premium);
                if (company != Entity.Null) premiums[company] = premium;
            }
            // With the capability off nothing keeps these current, so they are not kept.
            if (RequestedMode == CapabilityMode.Off) { premiums.Clear(); return; }
            lastCheck = last;
            Mod.Log.Info($"local-wages read {premiums.Count} workplaces' premiums from the save (format {format})");
        }

        public override void Run(bool apply)
        {
            uint frame = simulation.frameIndex;
            int checksPerDay = Math.Max(1, Mod.Settings?.WageChecksPerDay ?? 1);
            uint interval = (uint)(GameReads.FramesPerDay / checksPerDay);
            if (lastCheck == uint.MaxValue) { lastCheck = frame; return; }
            if (unchecked(frame - lastCheck) < interval) return;
            lastCheck = frame;

            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            float radius = Mod.Settings?.NearbyRadiusMetres ?? 500;
            var rules = new WageRules
            {
                Step = (Mod.Settings?.WageStepPercent ?? 2) / 100.0,
                Max = (Mod.Settings?.WageMaxPercent ?? 50) / 100.0,
                Min = -(Mod.Settings?.WageMaxPercent ?? 50) / 250.0,
            };

            // Where the people out of work live, on a grid so each workplace only looks
            // at those within its radius.
            var idle = new PointGrid(radius);
            using (var people = jobless.ToEntityArray(Allocator.Temp))
                foreach (var person in people)
                {
                    var citizen = em.GetComponentData<Citizen>(person);
                    if (citizen.GetAge() != CitizenAge.Adult) continue;
                    var household = em.GetComponentData<HouseholdMember>(person).m_Household;
                    if (household == Entity.Null || !em.HasComponent<PropertyRenter>(household)) continue;
                    if (em.HasComponent<TouristHousehold>(household) || em.HasComponent<CommuterHousehold>(household) || em.HasComponent<MovingAway>(household)) continue;
                    var home = em.GetComponentData<PropertyRenter>(household).m_Property;
                    if (home == Entity.Null || !em.HasComponent<Transform>(home)) continue;
                    var p = em.GetComponentData<Transform>(home).m_Position;
                    idle.Add(p.x, p.z);
                }

            int up = 0, down = 0, held = 0, paidWorkers = 0;
            long paid = 0;
            var seen = new HashSet<Entity>();
            using (var companies = workplaces.ToEntityArray(Allocator.Temp))
                foreach (var company in companies)
                {
                    seen.Add(company);
                    var site = em.GetComponentData<PropertyRenter>(company).m_Property;
                    if (site == Entity.Null || !em.HasComponent<Transform>(site)) continue;
                    var pos = em.GetComponentData<Transform>(site).m_Position;
                    var employees = em.GetBuffer<Employee>(company, true);
                    int open = Math.Max(0, em.GetComponentData<WorkProvider>(company).m_MaxWorkers - employees.Length);
                    double nearby = idle.WeightedCount(pos.x, pos.z, radius);
                    premiums.TryGetValue(company, out double premium);
                    var (next, step) = LocalWage.Step(premium, open, nearby, rules);
                    premiums[company] = next;
                    if (step == WageStep.Up) up++; else if (step == WageStep.Down) down++; else held++;
                    if (!apply || Math.Abs(next) < 1e-6) continue;

                    // Pay this check's share of the day's premium to each worker's household.
                    var companyMoney = em.GetBuffer<Resources>(company);
                    var workers = employees.ToNativeArray(Allocator.Temp);
                    foreach (var employee in workers)
                    {
                        if (!em.HasComponent<HouseholdMember>(employee.m_Worker)) continue;
                        var household = em.GetComponentData<HouseholdMember>(employee.m_Worker).m_Household;
                        if (household == Entity.Null || !em.HasBuffer<Resources>(household)) continue;
                        int amount = LocalWage.DailyAmount(economy.GetWage(employee.m_Level), next) / checksPerDay;
                        if (amount == 0) continue;
                        EconomyUtils.AddResources(Resource.Money, -amount, companyMoney);
                        EconomyUtils.AddResources(Resource.Money, amount, em.GetBuffer<Resources>(household));
                        companyMoney = em.GetBuffer<Resources>(company);
                        paid += amount; paidWorkers++;
                    }
                    workers.Dispose();
                }
            foreach (var gone in premiums.Keys.Where(c => !seen.Contains(c)).ToList()) premiums.Remove(gone);
            paidTotal += paid;
            var values = premiums.Values.ToList();
            Mod.Log.Info($"local-wages check {(apply ? "paid" : "would pay")}: {premiums.Count} workplaces, {idle.Count} adults out of work; " +
                         $"premium up {up}, down {down}, held {held}; range {(values.Count > 0 ? values.Min() : 0):P0} to {(values.Count > 0 ? values.Max() : 0):P0}, " +
                         $"average {(values.Count > 0 ? values.Average() : 0):P1}; " +
                         (apply ? $"paid {paid} to {paidWorkers} workers this check ({paidTotal} in all); " : "") +
                         $"{timer.Elapsed.TotalMilliseconds:F0} ms");
        }
    }
}
