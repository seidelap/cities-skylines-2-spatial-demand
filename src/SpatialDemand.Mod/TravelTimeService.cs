using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Shared read-only service: how long the trip from one building to another takes,
    // by the game's own route search. Requests go through the same queue the game's
    // job and home searches use, with the same kind of trip (on foot and by public
    // transport, and by car where the household has one), so the answer is the time
    // the game would give a resident for that trip, in the units the game keeps a
    // worker's last commute in.
    //
    // The game slows each road by its traffic at the hour a search runs, so searches
    // are sent only in the morning rush: every time is a rush hour time and they compare
    // like for like. The search is asked for stable results, without the random cost
    // the game otherwise puts on each road to vary routes.
    //
    // The game answers some frames later, so answers are kept: one for each pair of
    // streets (the street the home is on, the street the workplace is on) with and
    // without a car, until the next morning's rush, when it is asked again while the
    // old answer goes on being used. A caller that asks for a pair not yet known is told
    // so, and the pair is put in line. Nothing here changes the city: a request is a
    // small entity of the mod's own that carries the game's answer. A few hundred of
    // them are made once and used again and again, since making or removing an entity
    // makes the game wait for all its jobs. The answers are not saved; the request
    // entities are listed in a save so that they can be removed after a load.
    public partial class TravelTimeService : GameSystemBase, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        // The line holds a day's asking until the next rush.
        private const int MaxWaiting = 256, MaxAskedPerUpdate = 64, MaxInLine = 100000;
        // An answer older than half a day is from an earlier rush; one not asked for in
        // four days is dropped.
        private const uint RefreshFrames = GameReads.FramesPerDay / 2, DropFrames = 4 * GameReads.FramesPerDay, GiveUpFrames = 4096;
        private TimeSystem time = null!;
        private EntityQuery economyQuery;

        private struct Key : IEquatable<Key>
        {
            public Entity From, To;
            public bool Car;
            public bool Equals(Key other) => From == other.From && To == other.To && Car == other.Car;
            public override bool Equals(object obj) => obj is Key k && Equals(k);
            public override int GetHashCode() => unchecked(From.GetHashCode() * 397 ^ To.GetHashCode() * 31 ^ (Car ? 1 : 0));
        }

        private struct Answer { public float Units; public uint Frame; public bool None; }
        private struct Asked { public Key Key; public uint Frame; }
        private struct Wanted { public Key Key; public Entity From, To; }

        private SimulationSystem simulation = null!;
        private PathfindSetupSystem setup = null!;
        private readonly Dictionary<Key, Answer> known = new Dictionary<Key, Answer>();
        private readonly Dictionary<Entity, Asked> waiting = new Dictionary<Entity, Asked>();
        private readonly Stack<Entity> spare = new Stack<Entity>();
        private bool made;
        private readonly HashSet<Key> busy = new HashSet<Key>();
        private readonly Queue<Wanted> inLine = new Queue<Wanted>();
        private readonly List<Entity> leftFromSave = new List<Entity>();
        private long asked, answered, none, gaveUp, waitFrames;
        private uint lastSummary;

        // Whether anything uses it: it asks the game for nothing otherwise.
        private static bool Wanted_ => Mod.Settings != null && Mod.Settings.JobChoice != SpatialDemand.Core.CapabilityMode.Off;

        public int Known => known.Count;
        public int Waiting => waiting.Count + inLine.Count;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            setup = World.GetOrCreateSystemManaged<PathfindSetupSystem>();
            time = World.GetOrCreateSystemManaged<TimeSystem>();
            economyQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        // Whether it is the morning rush, when searches are sent.
        public bool Rush => !economyQuery.IsEmptyIgnoreFilter &&
            SpatialDemand.Core.JobChoice.RushHour(time.normalizedTime, economyQuery.GetSingleton<EconomyParameterData>().m_WorkDayStart);

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            known.Clear(); waiting.Clear(); busy.Clear(); inLine.Clear(); leftFromSave.Clear(); spare.Clear(); made = false;
        }

        public void SetDefaults(Context context) => leftFromSave.Clear();

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            var live = waiting.Keys.Concat(spare).Where(e => em.Exists(e)).ToList();
            writer.Write(SaveFormat);
            writer.Write(live.Count);
            foreach (var e in live) writer.Write(e);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            leftFromSave.Clear();
            reader.Read(out int format);
            if (!CapabilitySystem.KnownFormat("travel times", format, SaveFormat)) return;
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity e);
                if (e != Entity.Null) leftFromSave.Add(e);
            }
        }

        // The street a building is on, which is what answers are kept by.
        private bool Street(Entity building, out Entity street)
        {
            street = Entity.Null;
            var em = EntityManager;
            if (building == Entity.Null || !em.Exists(building) || !em.HasComponent<Building>(building)) return false;
            street = em.GetComponentData<Building>(building).m_RoadEdge;
            return street != Entity.Null;
        }

        // The trip's time in the game's commute units. False where it is not known yet
        // (it is then put in line); known with none set where the game finds no route.
        // Call from the main thread after completing jobs.
        public bool TryGet(Entity fromBuilding, Entity toBuilding, bool car, out float units, out bool noRoute)
        {
            units = 0; noRoute = false;
            if (!Street(fromBuilding, out var from) || !Street(toBuilding, out var to)) { noRoute = true; return true; }
            var key = new Key { From = from, To = to, Car = car };
            uint frame = simulation.frameIndex;
            if (known.TryGetValue(key, out var answer))
            {
                units = answer.Units; noRoute = answer.None;
                if (unchecked(frame - answer.Frame) >= RefreshFrames) Line(key, fromBuilding, toBuilding);
                return true;
            }
            Line(key, fromBuilding, toBuilding);
            return false;
        }

        private void Line(Key key, Entity from, Entity to)
        {
            if (busy.Contains(key) || inLine.Count >= MaxInLine) return;
            busy.Add(key);
            inLine.Enqueue(new Wanted { Key = key, From = from, To = to });
        }

        protected override void OnUpdate()
        {
            long started = Timing.Start();
            try { Work(); }
            catch (Exception error)
            {
                Mod.Log.Error(error, "travel times stopped; job choice sees no travel times");
                Enabled = false;
            }
            finally { Timing.Stop("travel times", started); }
        }

        private void Work()
        {
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            foreach (var e in leftFromSave)
                if (em.Exists(e) && em.HasComponent<PathInformation>(e) && em.GetComponentCount(e) == 1) em.DestroyEntity(e);
            leftFromSave.Clear();
            if (!Wanted_)
            {
                if (made)
                {
                    foreach (var e in waiting.Keys.Concat(spare)) if (em.Exists(e)) em.DestroyEntity(e);
                    waiting.Clear(); spare.Clear(); made = false;
                }
                known.Clear(); busy.Clear(); inLine.Clear();
                return;
            }
            if (waiting.Count > 0)
            {
                em.CompleteDependencyBeforeRO<PathInformation>();
                List<Entity>? done = null;
                foreach (var kv in waiting)
                {
                    var e = kv.Key;
                    bool gone = !em.Exists(e);
                    var info = gone ? default : em.GetComponentData<PathInformation>(e);
                    bool pending = !gone && (info.m_State & PathFlags.Pending) != 0;
                    if (pending && unchecked(frame - kv.Value.Frame) < GiveUpFrames) continue;
                    bool noRoute = gone || pending || info.m_Destination == Entity.Null || info.m_Distance < 0 || (info.m_State & PathFlags.Failed) != 0;
                    known[kv.Value.Key] = new Answer { Units = noRoute ? 0 : info.m_Duration, Frame = frame, None = noRoute };
                    busy.Remove(kv.Value.Key);
                    if (pending || gone) gaveUp++; else { answered++; waitFrames += unchecked(frame - kv.Value.Frame); if (noRoute) none++; }
                    (done ??= new List<Entity>()).Add(e);
                }
                if (done != null)
                    foreach (var e in done) { waiting.Remove(e); if (em.Exists(e)) spare.Push(e); }
            }
            if (inLine.Count > 0 && !made)
            {
                // All the request entities at once: the one time the game is made to wait.
                for (int i = 0; i < MaxWaiting; i++)
                {
                    var e = em.CreateEntity();
                    em.AddComponentData(e, default(PathInformation));
                    spare.Push(e);
                }
                made = true;
            }
            if (inLine.Count > 0 && spare.Count > 0 && Rush)
            {
                var queue = setup.GetQueue(this, 64);
                int now = 0;
                while (inLine.Count > 0 && spare.Count > 0 && now < MaxAskedPerUpdate)
                {
                    var want = inLine.Dequeue();
                    if (!em.Exists(want.From) || !em.Exists(want.To)) { busy.Remove(want.Key); continue; }
                    var request = spare.Pop();
                    if (!em.Exists(request)) { busy.Remove(want.Key); continue; }
                    em.SetComponentData(request, new PathInformation { m_State = PathFlags.Pending });
                    queue.Enqueue(Item(request, want.From, want.To, want.Key.Car));
                    waiting[request] = new Asked { Key = want.Key, Frame = frame };
                    asked++; now++;
                }
            }
            if (unchecked(frame - lastSummary) >= 16384)
            {
                lastSummary = frame;
                foreach (var old in known.Where(kv => unchecked(frame - kv.Value.Frame) >= DropFrames).Select(kv => kv.Key).ToList()) known.Remove(old);
                Mod.Log.Info($"travel times (time of day {time.normalizedTime * 24:F1} h{(Rush ? ", rush" : "")}): {known.Count} pairs of streets known; asked the game {asked} times, answered {answered} ({none} with no route), gave up on {gaveUp}; " +
                             $"an answer took {(answered > 0 ? waitFrames / (double)answered : 0):F0} frames on average; {waiting.Count} waiting, {inLine.Count} in line");
            }
        }

        // A commuter's trip, as the game's home search asks for one: on foot and by
        // public transport, and by car with parking where the household has one.
        // An end that is a street is a place the car is driving through, not parked at.
        internal static SetupQueueItem Item(Entity owner, Entity from, Entity to, bool car,
            bool wantRoute = false, bool fromStreet = false, bool toStreet = false, PathfindFlags extra = 0)
        {
            var parameters = new PathfindParameters
            {
                m_MaxSpeed = 111.111115f,
                m_WalkSpeed = 1.6666667f,
                m_Weights = new PathfindWeights(1f, 1f, 1f, 1f),
                m_Methods = PathMethod.Pedestrian | PathMethod.PublicTransportDay,
                m_PathfindFlags = PathfindFlags.Stable | PathfindFlags.Simplified | (wantRoute ? 0 : PathfindFlags.IgnorePath) | extra,
            };
            var origin = new SetupQueueTarget { m_Type = SetupTargetType.CurrentLocation, m_Methods = PathMethod.Pedestrian, m_Entity = from };
            var destination = new SetupQueueTarget { m_Type = SetupTargetType.CurrentLocation, m_Methods = PathMethod.Pedestrian, m_Entity = to };
            if (car)
            {
                parameters.m_Methods |= PathMethod.Road | PathMethod.Parking | PathMethod.MediumRoad;
                parameters.m_ParkingSize = float.MinValue;
                parameters.m_IgnoredRules |= RuleFlags.ForbidCombustionEngines | RuleFlags.ForbidHeavyTraffic | RuleFlags.ForbidSlowTraffic | RuleFlags.AvoidBicycles;
                origin.m_Methods |= PathMethod.Road | PathMethod.MediumRoad;
                origin.m_RoadTypes |= Game.Net.RoadTypes.Car;
                destination.m_Methods |= PathMethod.Road | PathMethod.MediumRoad;
                destination.m_RoadTypes |= Game.Net.RoadTypes.Car;
            }
            if (fromStreet) origin.m_Methods = PathMethod.Road | PathMethod.MediumRoad;
            if (toStreet) destination.m_Methods = PathMethod.Road | PathMethod.MediumRoad;
            return new SetupQueueItem(owner, parameters, origin, destination);
        }
    }
}
