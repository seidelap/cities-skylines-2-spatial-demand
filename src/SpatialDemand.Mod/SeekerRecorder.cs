using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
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
    //
    // The record is saved with the city, as the game saves its own systems' state, so
    // that a loaded city knows who looked for a home over the last day and does not
    // have to wait a day to find out. A save made with the mod still loads without
    // it: the game skips the data of a system it does not have.
    public partial class SeekerRecorder : GameSystemBase, IDefaultSerializable
    {
        private const int SaveFormat = 1;

        public sealed class Seeker
        {
            public Entity Household;
            public uint Frame;
            public int Income, Size, Children, Happiness;
            // The rent it pays where it lives now.
            public int CurrentRent;
            public bool NeedsSupport;
            public Entity CurrentHome;
        }

        private EntityQuery seekers;
        private SimulationSystem simulation = null!;
        private TaxSystem taxes = null!;
        private readonly Dictionary<Entity, Seeker> recent = new Dictionary<Entity, Seeker>();
        // Enough for a day's seekers in a large city. How many there are is what
        // tells the projection how many households each one it looks at stands for.
        private const int MaxRemembered = 100000;
        // A household still looking is read again this often, not at every pass.
        private const uint RereadFrames = 1024;
        private uint lastForget;
        private int skipUpdates;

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
        // This runs before the save is read, which then fills the record again.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            recent.Clear();
        }

        // A save with nothing from this system in it: a city never run with the mod.
        public void SetDefaults(Context context) => recent.Clear();

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            var all = recent.Values.ToList();
            writer.Write(SaveFormat);
            writer.Write(all.Count);
            foreach (var s in all)
            {
                // A household that has left the city has no entity to point at.
                writer.Write(s.Household != Entity.Null && em.Exists(s.Household) ? s.Household : Entity.Null);
                writer.Write(s.CurrentHome != Entity.Null && em.Exists(s.CurrentHome) ? s.CurrentHome : Entity.Null);
                writer.Write(s.Frame);
                writer.Write(s.Income); writer.Write(s.Size); writer.Write(s.Children); writer.Write(s.Happiness);
                writer.Write(s.CurrentRent);
                writer.Write(s.NeedsSupport);
            }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            recent.Clear();
            reader.Read(out int format);
            if (!CapabilitySystem.KnownFormat("seeker recorder", format, SaveFormat)) return;
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                var s = new Seeker();
                reader.Read(out s.Household);
                reader.Read(out s.CurrentHome);
                reader.Read(out s.Frame);
                reader.Read(out s.Income); reader.Read(out s.Size); reader.Read(out s.Children); reader.Read(out s.Happiness);
                reader.Read(out s.CurrentRent);
                reader.Read(out s.NeedsSupport);
                // Households that had left share no entity, so each gets a key of its
                // own that no real entity can have. The key is never handed to the game.
                var key = s.Household != Entity.Null ? s.Household : new Entity { Index = i, Version = -1 };
                recent[key] = s;
            }
            Mod.Log.Info($"seeker recorder read {recent.Count} home seekers from the save (format {format})");
        }

        protected override void OnUpdate()
        {
            long started = Timing.Start();
            try { Work(); }
            finally { Timing.Stop("seeker recorder", started); }
        }

        private void Work()
        {
            if (stopped) return;
            // With nothing using the record it is not kept: switched on later, a
            // capability must not judge by households that looked days ago.
            if (!Wanted) { recent.Clear(); return; }
            // Even asking whether any household is looking means waiting for the
            // game's jobs first. Where that wait is long, which is a large city,
            // households also wait many updates for the game's search to reach them,
            // so three updates in four are skipped.
            if (skipUpdates > 0) { skipUpdates--; return; }
            long waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            // The window is kept whether or not any household is looking right now.
            if (seekers.IsEmpty) { ForgetOld(simulation.frameIndex); return; }
            try
            {
                EntityManager.CompleteAllTrackedJobs();
                double waitedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - waitStarted) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (waitedMs > 2) skipUpdates = 3;
                var em = EntityManager;
                var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
                var workers = GetComponentLookup<Worker>(true);
                var citizens = GetComponentLookup<Citizen>(true);
                var health = GetComponentLookup<HealthProblem>(true);
                var students = GetComponentLookup<Game.Citizens.Student>(true);
                var rates = taxes.GetTaxRates();
                uint frame = simulation.frameIndex;
                using var entities = seekers.ToEntityArray(Allocator.Temp);
                foreach (var household in entities)
                {
                    if (recent.TryGetValue(household, out var before) && unchecked(frame - before.Frame) < RereadFrames) continue;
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
                    bool rents = em.HasComponent<PropertyRenter>(household);
                    var renting = rents ? em.GetComponentData<PropertyRenter>(household) : default;
                    var home = rents ? renting.m_Property : Entity.Null;
                    recent[household] = new Seeker
                    {
                        Household = household, Frame = frame,
                        Income = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates),
                        CurrentRent = rents ? renting.m_Rent : 0,
                        NeedsSupport = CitizenUtils.IsHouseholdNeedSupport(members, ref citizens, ref students),
                        Size = members.Length, Children = children, Happiness = happy / members.Length,
                        CurrentHome = home,
                    };
                }
                ForgetOld(frame);
            }
            catch (System.Exception error)
            {
                stopped = true;
                Mod.Log.Error(error, "seeker recorder stopped; capabilities that use it see no seekers");
            }
        }

        private void ForgetOld(uint frame)
        {
            if (unchecked(frame - lastForget) < RereadFrames && recent.Count <= MaxRemembered) return;
            lastForget = frame;
            uint window = (uint)(System.Math.Max(0.05f, Mod.Settings?.SeekerWindowDays ?? 1f) * GameReads.FramesPerDay);
            foreach (var old in recent.Where(p => unchecked(frame - p.Value.Frame) > window).Select(p => p.Key).ToList())
                recent.Remove(old);
            if (recent.Count > MaxRemembered)
                foreach (var old in recent.OrderBy(p => p.Value.Frame).Take(recent.Count - MaxRemembered).Select(p => p.Key).ToList())
                    recent.Remove(old);
        }

        // The recorded seekers, most recent first. Where there are more than the limit,
        // every so-many-th of them, so that those looked at are households from the
        // whole window and each stands for the same number. offset, from 0 to 1, moves
        // where the counting starts, so that different looks see different households.
        public List<Seeker> Recent(int limit, double offset = 0)
        {
            if (recent.Count <= limit) return recent.Values.OrderByDescending(s => s.Frame).ToList();
            var all = new Seeker[recent.Count];
            recent.Values.CopyTo(all, 0);
            var sample = new List<Seeker>(limit);
            double step = all.Length / (double)limit;
            offset -= Math.Floor(offset);
            for (int i = 0; i < limit; i++) sample.Add(all[Math.Min(all.Length - 1, (int)((i + offset) * step))]);
            return sample.OrderByDescending(s => s.Frame).ToList();
        }
    }
}
