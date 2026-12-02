using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Shared read-only service: remembers every household that looked for a home over a
    // recent window, including those that later left the city without one. It runs just
    // before the game's home search, reads the households that search is about to
    // process, and never changes them. It records only while some capability that uses
    // it is switched on.
    public partial class SeekerRecorder : GameSystemBase
    {
        public sealed class Seeker
        {
            public Entity Household;
            public uint Frame;
            public int Income, Size, Children, Happiness;
            // What the household spends in a day apart from rent and its home's bills.
            public int Spending;
            public bool NeedsSupport;
            public Entity CurrentHome;
        }

        private EntityQuery seekers;
        private HouseholdCosts costs = null!;
        private SimulationSystem simulation = null!;
        private TaxSystem taxes = null!;
        private readonly Dictionary<Entity, Seeker> recent = new Dictionary<Entity, Seeker>();
        private const int MaxRemembered = 4000;

        private bool stopped;

        // Recording costs time, so it happens only while a capability that uses it is on.
        private static bool Wanted => Mod.Settings != null &&
            (Mod.Settings.MarketLandValue != SpatialDemand.Core.CapabilityMode.Off ||
             Mod.Settings.Construction != SpatialDemand.Core.CapabilityMode.Off ||
             Mod.Settings.DemandDisplay == DisplayMode.On ||
             Mod.Settings.PredictionCheck == DiagnosticMode.Observe);
        public int Count => recent.Count;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            taxes = World.GetOrCreateSystemManaged<TaxSystem>();
            costs = World.GetOrCreateSystemManaged<HouseholdCosts>();
            seekers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertySeeker>(), ComponentType.ReadOnly<HouseholdCitizen>() },
                None = new[]
                {
                    ComponentType.ReadOnly<MovingAway>(), ComponentType.ReadOnly<TouristHousehold>(), ComponentType.ReadOnly<CommuterHousehold>(),
                    ComponentType.ReadOnly<CurrentBuilding>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                },
            });
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        // Households of the city that was loaded before mean nothing in the next one.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            recent.Clear();
        }

        protected override void OnUpdate()
        {
            if (stopped || !Wanted || seekers.IsEmpty) return;
            try
            {
                EntityManager.CompleteAllTrackedJobs();
                var em = EntityManager;
                var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
                var workers = GetComponentLookup<Worker>(true);
                var citizens = GetComponentLookup<Citizen>(true);
                var health = GetComponentLookup<HealthProblem>(true);
                var students = GetComponentLookup<Game.Citizens.Student>(true);
                var rates = taxes.GetTaxRates();
                uint frame = simulation.frameIndex;
                costs.Refresh(frame, economy);
                using var entities = seekers.ToEntityArray(Allocator.Temp);
                foreach (var household in entities)
                {
                    var members = em.GetBuffer<HouseholdCitizen>(household, true);
                    if (members.Length == 0) continue;
                    int children = 0, happy = 0;
                    for (int i = 0; i < members.Length; i++)
                    {
                        if (!citizens.HasComponent(members[i].m_Citizen)) continue;
                        var c = citizens[members[i].m_Citizen];
                        happy += c.Happiness;
                        if (c.GetAge() == CitizenAge.Child) children++;
                    }
                    var home = em.HasComponent<PropertyRenter>(household) ? em.GetComponentData<PropertyRenter>(household).m_Property : Entity.Null;
                    recent[household] = new Seeker
                    {
                        Household = household, Frame = frame,
                        Income = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates),
                        Spending = (int)System.Math.Min(int.MaxValue, costs.Spending(household, economy)),
                        NeedsSupport = CitizenUtils.IsHouseholdNeedSupport(members, ref citizens, ref students),
                        Size = members.Length, Children = children, Happiness = happy / members.Length,
                        CurrentHome = home,
                    };
                }
                Forget(frame);
            }
            catch (System.Exception error)
            {
                stopped = true;
                Mod.Log.Error(error, "seeker recorder stopped; capabilities that use it see no seekers");
            }
        }

        private void Forget(uint frame)
        {
            uint window = (uint)(System.Math.Max(0.05f, Mod.Settings?.SeekerWindowDays ?? 1f) * GameReads.FramesPerDay);
            foreach (var old in recent.Where(p => unchecked(frame - p.Value.Frame) > window).Select(p => p.Key).ToList())
                recent.Remove(old);
            if (recent.Count > MaxRemembered)
                foreach (var old in recent.OrderBy(p => p.Value.Frame).Take(recent.Count - MaxRemembered).Select(p => p.Key).ToList())
                    recent.Remove(old);
        }

        // The most recent seekers first, up to a limit.
        public List<Seeker> Recent(int limit) =>
            recent.Values.OrderByDescending(s => s.Frame).Take(limit).ToList();
    }
}
