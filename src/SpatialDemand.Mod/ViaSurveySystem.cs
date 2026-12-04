using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Pathfind;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace SpatialDemand.Mod
{
    // A measurement, not a capability: would via points give good commute times here?
    // Once per load, while its setting is on, it takes car owners' commutes of over a
    // kilometre and asks the game for their routes. From some of them it chooses the
    // streets most routes pass; on the rest it compares "home to the street" plus "the
    // street to work", the least over the chosen streets, with the direct search made
    // at the same time. It writes the result to the log and changes nothing.
    public partial class ViaSurveySystem : GameSystemBase, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        private const int Sampled = 800, Testing = 200, MostVias = 64, TriedVias = 32;
        private const int Pool = 256, AskedPerUpdate = 64;
        private const float FarEnough = 1000f, NearAnEnd = 600f;
        private const uint GiveUpFrames = 8192;

        private enum Stage { Waiting, Routes, Legs, Done }

        private sealed class Trip
        {
            public Entity Home, Work;
            public float Distance;
            public PathInformation Direct;
            public bool Drove;
            public HashSet<Entity> Streets = new HashSet<Entity>();
            // Cost and time for each via, to it and from it; NaN where no route.
            public float2[] To = Array.Empty<float2>(), From = Array.Empty<float2>();
        }

        // Via -1: the direct search. Leg 0 to the via, 1 from it.
        private struct Ask { public Trip Trip; public int Via, Leg; public uint Frame; }

        private PathfindSetupSystem setup = null!;
        private SimulationSystem simulation = null!;
        private EntityQuery workers;
        private Stage stage;
        private readonly List<Trip> training = new List<Trip>(), testing = new List<Trip>();
        private List<Entity> vias = new List<Entity>();
        private readonly Queue<Ask> inLine = new Queue<Ask>();
        private readonly Dictionary<Entity, Ask> waiting = new Dictionary<Entity, Ask>();
        private readonly Stack<Entity> spare = new Stack<Entity>();
        private readonly List<Entity> leftFromSave = new List<Entity>();
        private long asked, gaveUp;
        private uint started;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            setup = World.GetOrCreateSystemManaged<PathfindSetupSystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            workers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<Worker>(), ComponentType.ReadOnly<HouseholdMember>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            stage = Stage.Waiting;
            training.Clear(); testing.Clear(); vias.Clear(); inLine.Clear(); waiting.Clear(); spare.Clear(); leftFromSave.Clear();
            asked = gaveUp = 0;
        }

        public void SetDefaults(Context context) => leftFromSave.Clear();

        // The request entities are listed in a save so that a load can remove them.
        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var live = waiting.Keys.Concat(spare).Where(e => EntityManager.Exists(e)).ToList();
            writer.Write(SaveFormat);
            writer.Write(live.Count);
            foreach (var e in live) writer.Write(e);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            leftFromSave.Clear();
            reader.Read(out int format);
            if (!CapabilitySystem.KnownFormat("via survey", format, SaveFormat)) return;
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity e);
                if (e != Entity.Null) leftFromSave.Add(e);
            }
        }

        protected override void OnUpdate()
        {
            long clock = Timing.Start();
            try { Work(); }
            catch (Exception error)
            {
                Mod.Log.Error(error, "via survey stopped");
                Enabled = false;
            }
            finally { Timing.Stop("via survey", clock); }
        }

        private void Work()
        {
            var em = EntityManager;
            foreach (var e in leftFromSave)
                if (em.Exists(e) && em.HasComponent<PathInformation>(e)) em.DestroyEntity(e);
            leftFromSave.Clear();
            if (Mod.Settings == null || !Mod.Settings.ViaSurvey)
            {
                if (stage == Stage.Routes || stage == Stage.Legs) { Finish(); stage = Stage.Waiting; }
                return;
            }
            uint frame = simulation.frameIndex;
            if (stage == Stage.Waiting)
            {
                if (workers.IsEmptyIgnoreFilter) return;
                Sample();
                started = frame;
                stage = Stage.Routes;
                Mod.Log.Info($"via-survey: asking for the routes of {training.Count} commutes to choose via points from; {testing.Count} more to test them on");
                foreach (var t in training) inLine.Enqueue(new Ask { Trip = t, Via = -1 });
                for (int i = 0; i < Pool; i++)
                {
                    var e = em.CreateEntity();
                    em.AddComponentData(e, default(PathInformation));
                    em.AddBuffer<PathElement>(e);
                    spare.Push(e);
                }
            }
            if (stage == Stage.Done) return;
            Collect(frame);
            Send(frame);
            if (inLine.Count > 0 || waiting.Count > 0) return;
            if (stage == Stage.Routes) Choose();
            else { Report(frame); Finish(); stage = Stage.Done; }
        }

        private void Sample()
        {
            var em = EntityManager;
            EntityManager.CompleteAllTrackedJobs();
            using var all = workers.ToEntityArray(Allocator.Temp);
            var owned = GetBufferLookup<Game.Vehicles.OwnedVehicle>(true);
            var cars = GetComponentLookup<Game.Vehicles.PersonalCar>(true);
            var found = new List<Trip>();
            // Spread over the city's workers: a step that is coprime with most counts.
            int step = Math.Max(1, all.Length / 8000) * 2 + 1;
            for (int n = 0, i = 0; n < all.Length && found.Count < Sampled; n++, i = (i + step) % all.Length)
            {
                var citizen = all[i];
                var household = em.GetComponentData<HouseholdMember>(citizen).m_Household;
                if (household == Entity.Null || !em.Exists(household) || !em.HasComponent<PropertyRenter>(household)) continue;
                if (!CitizenUtils.HouseholdHasCar(household, owned, cars)) continue;
                var home = em.GetComponentData<PropertyRenter>(household).m_Property;
                var workplace = em.GetComponentData<Worker>(citizen).m_Workplace;
                if (workplace == Entity.Null || !em.Exists(workplace) || em.HasComponent<Game.Objects.OutsideConnection>(workplace)) continue;
                var work = em.HasComponent<PropertyRenter>(workplace) ? em.GetComponentData<PropertyRenter>(workplace).m_Property : workplace;
                if (home == Entity.Null || work == Entity.Null || !em.HasComponent<Transform>(home) || !em.HasComponent<Transform>(work)) continue;
                float d = math.distance(em.GetComponentData<Transform>(home).m_Position.xz, em.GetComponentData<Transform>(work).m_Position.xz);
                if (d < FarEnough) continue;
                found.Add(new Trip { Home = home, Work = work, Distance = d });
            }
            // Every other one to test on until there are enough of those, so that both sets
            // are spread alike. Those that turn out not to drive drop out of either.
            for (int i = 0; i < found.Count; i++) (i % 2 == 0 && testing.Count < Testing ? testing : training).Add(found[i]);
        }

        private void Send(uint frame)
        {
            if (inLine.Count == 0 || spare.Count == 0) return;
            var em = EntityManager;
            var queue = setup.GetQueue(this, 64);
            for (int now = 0; inLine.Count > 0 && spare.Count > 0 && now < AskedPerUpdate; now++)
            {
                var ask = inLine.Dequeue();
                var trip = ask.Trip;
                var via = ask.Via < 0 ? Entity.Null : vias[ask.Via];
                var from = ask.Via >= 0 && ask.Leg == 1 ? via : trip.Home;
                var to = ask.Via >= 0 && ask.Leg == 0 ? via : trip.Work;
                if (!em.Exists(from) || !em.Exists(to)) continue;
                var request = spare.Pop();
                em.SetComponentData(request, new PathInformation { m_State = PathFlags.Pending });
                em.GetBuffer<PathElement>(request).Clear();
                queue.Enqueue(TravelTimeService.Item(request, from, to, true,
                    wantRoute: ask.Via < 0, fromStreet: ask.Via >= 0 && ask.Leg == 1, toStreet: ask.Via >= 0 && ask.Leg == 0));
                ask.Frame = frame;
                waiting[request] = ask;
                asked++;
            }
        }

        private void Collect(uint frame)
        {
            if (waiting.Count == 0) return;
            var em = EntityManager;
            em.CompleteDependencyBeforeRO<PathInformation>();
            em.CompleteDependencyBeforeRO<PathElement>();
            var done = new List<Entity>();
            foreach (var kv in waiting)
            {
                var info = em.GetComponentData<PathInformation>(kv.Key);
                bool pending = (info.m_State & PathFlags.Pending) != 0;
                if (pending && unchecked(frame - kv.Value.Frame) < GiveUpFrames) continue;
                if (pending) gaveUp++;
                bool route = !pending && info.m_Distance >= 0 && info.m_Destination != Entity.Null && (info.m_State & PathFlags.Failed) == 0;
                var ask = kv.Value;
                var trip = ask.Trip;
                if (ask.Via >= 0)
                    (ask.Leg == 0 ? trip.To : trip.From)[ask.Via] = route ? new float2(info.m_TotalCost, info.m_Duration) : new float2(float.NaN, float.NaN);
                else if (route)
                {
                    trip.Direct = info;
                    trip.Drove = (info.m_Methods & (PathMethod.Road | PathMethod.MediumRoad)) != 0;
                    if (trip.Drove) Streets(trip, em.GetBuffer<PathElement>(kv.Key, true));
                }
                done.Add(kv.Key);
            }
            foreach (var e in done) { waiting.Remove(e); spare.Push(e); }
        }

        // The streets a route passes, away from its own two ends: a street at an end
        // would be on the route whatever it was like as a via point.
        private void Streets(Trip trip, DynamicBuffer<PathElement> path)
        {
            var em = EntityManager;
            var home = em.GetComponentData<Transform>(trip.Home).m_Position.xz;
            var work = em.GetComponentData<Transform>(trip.Work).m_Position.xz;
            foreach (var element in path)
            {
                var lane = element.m_Target;
                if (!em.Exists(lane) || !em.HasComponent<Owner>(lane)) continue;
                var street = em.GetComponentData<Owner>(lane).m_Owner;
                if (!em.HasComponent<Game.Net.Road>(street) || !em.HasComponent<Game.Net.Curve>(street)) continue;
                var curve = em.GetComponentData<Game.Net.Curve>(street).m_Bezier;
                var middle = (curve.a.xz + curve.d.xz) * 0.5f;
                if (math.distance(middle, home) < NearAnEnd || math.distance(middle, work) < NearAnEnd) continue;
                trip.Streets.Add(street);
            }
        }

        private void Choose()
        {
            training.RemoveAll(t => !t.Drove);
            vias = ViaChoice.Cover(training.Select(t => (ICollection<Entity>)t.Streets).ToList(), MostVias);
            if (vias.Count == 0)
            {
                Mod.Log.Info("via-survey: no routes to choose via points from");
                Finish(); stage = Stage.Done;
                return;
            }
            int tried = Math.Min(TriedVias, vias.Count);
            foreach (var t in testing)
            {
                t.To = Enumerable.Repeat(new float2(float.NaN, float.NaN), tried).ToArray();
                t.From = (float2[])t.To.Clone();
                // A trip's direct search and its legs together, on the same traffic.
                inLine.Enqueue(new Ask { Trip = t, Via = -1 });
                for (int v = 0; v < tried; v++)
                {
                    inLine.Enqueue(new Ask { Trip = t, Via = v, Leg = 0 });
                    inLine.Enqueue(new Ask { Trip = t, Via = v, Leg = 1 });
                }
            }
            stage = Stage.Legs;
        }

        private void Report(uint frame)
        {
            var drove = testing.Where(t => t.Drove).ToList();
            var routes = drove.Select(t => (ICollection<Entity>)t.Streets).ToList();
            Mod.Log.Info($"via-survey: {training.Count} routes to choose from, {drove.Count} of {testing.Count} test trips driven; {asked} searches ({gaveUp} given up) in {unchecked(frame - started)} frames");
            Mod.Log.Info("via-survey: share of test routes passing a chosen street: " +
                         string.Join(", ", new[] { 8, 16, 32, 64 }.Select(k => $"{k}: {ViaChoice.Covered(routes, vias, k):P0}")));
            foreach (int k in new[] { 8, 16, 32 })
            {
                foreach (var band in new[] { (name: "all", low: 0f, high: float.MaxValue), (name: "1-2 km", low: 0f, high: 2000f), (name: "2-4 km", low: 2000f, high: 4000f), (name: "over 4 km", low: 4000f, high: float.MaxValue) })
                {
                    var time = new List<double>();
                    var cost = new List<double>();
                    foreach (var t in drove)
                    {
                        if (t.Distance < band.low || t.Distance >= band.high || t.Direct.m_Duration <= 0 || t.Direct.m_TotalCost <= 0) continue;
                        int best = -1;
                        float least = float.MaxValue;
                        for (int v = 0; v < Math.Min(k, t.To.Length); v++)
                        {
                            float c = t.To[v].x + t.From[v].x;
                            if (c < least) { least = c; best = v; }
                        }
                        if (best < 0) continue;
                        cost.Add(least / t.Direct.m_TotalCost);
                        time.Add((t.To[best].y + t.From[best].y) / t.Direct.m_Duration);
                    }
                    if (time.Count == 0) continue;
                    Mod.Log.Info($"via-survey: {k} via points, {band.name} ({time.Count} trips): time by via / direct median {ViaChoice.Percentile(time, 0.5):F2}, " +
                                 $"90th {ViaChoice.Percentile(time, 0.9):F2}; within 5% {time.Count(r => Math.Abs(r - 1) <= 0.05) / (double)time.Count:P0}, " +
                                 $"within 15% {time.Count(r => Math.Abs(r - 1) <= 0.15) / (double)time.Count:P0}; more than 5% under {time.Count(r => r < 0.95) / (double)time.Count:P0}; " +
                                 $"cost median {ViaChoice.Percentile(cost, 0.5):F2}, 90th {ViaChoice.Percentile(cost, 0.9):F2}");
                }
            }
        }

        private void Finish()
        {
            var em = EntityManager;
            em.CompleteDependencyBeforeRW<PathInformation>();
            foreach (var e in waiting.Keys.Concat(spare).ToList()) if (em.Exists(e)) em.DestroyEntity(e);
            waiting.Clear(); spare.Clear(); inLine.Clear(); training.Clear(); testing.Clear(); vias.Clear();
        }
    }
}
