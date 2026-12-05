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
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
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
    // old answer goes on being used.
    //
    // There are two ways of asking, chosen in the settings. One search a trip, through
    // the game's setup queue, as above. Or one search a person: the mod hands the game's
    // search queue the lanes in front of the home and of every workplace the person
    // compares, and the game's search, asked for many destinations, returns the time to
    // each of them in one go; answers are kept per home and car, until the next morning.
    // In both, a caller that asks for a pair not yet known is told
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

        // One search a person: the answers by home and car, what is being asked for, and
        // a few request entities of their own (these carry a list of answers).
        private struct HomeKey : IEquatable<HomeKey>
        {
            public Entity Home; public bool Car;
            public bool Equals(HomeKey o) => Home == o.Home && Car == o.Car;
            public override bool Equals(object obj) => obj is HomeKey k && Equals(k);
            public override int GetHashCode() => Home.GetHashCode() * 2 + (Car ? 1 : 0);
        }
        // What a home's searches found, and for each place how far the search that asked
        // for it spread (in the search's cost) and when: a place asked for and not found
        // is further than that.
        private struct Ask { public float Cost; public uint Frame; }
        private sealed class Reach
        {
            public Dictionary<Entity, float> Units = new Dictionary<Entity, float>();
            public Dictionary<Entity, Ask> Asked = new Dictionary<Entity, Ask>();
            public uint Frame;
            // The last search asked to time a set of places together, at one moment:
            // what it found, kept apart from the answers of other searches.
            public Together? Together;
        }
        private sealed class Together
        {
            public HashSet<Entity> Places = new HashSet<Entity>();
            public Dictionary<Entity, float> Units = new Dictionary<Entity, float>();
            public float Cost;
            public uint Frame;
        }
        private struct ManyAsked { public HomeKey Key; public List<Entity> Places; public float Cost; public uint Frame; public bool Together; }
        private readonly Dictionary<HomeKey, (HashSet<Entity> Places, float Cost)> wantedTogether = new Dictionary<HomeKey, (HashSet<Entity>, float)>();
        private readonly HashSet<HomeKey> togetherAsked = new HashSet<HomeKey>();
        private const int MaxWaitingMany = 64, MaxAskedManyPerUpdate = 16, MaxResults = 512;
        // How far a person's search may spread at most: two hours one way, in the game's
        // time units (182 of them an hour). In the search's own cost that is about 1.7 for
        // each unit, measured on Granit. A search stops there instead of covering the
        // whole city to reach a far workplace; one beyond it has no route. A search for
        // less than that spreads to a quarter more than the time asked for, as a route's
        // cost for its time varies.
        public const float MaxUnits = 182f * 2f;
        private const float CostPerUnit = 1.7f, CostSlack = 1.25f;
        private const float MaxSearchCost = CostPerUnit * MaxUnits;
        private static float SearchCost(float units) => units >= MaxUnits ? MaxSearchCost : Math.Min(MaxSearchCost, units * CostPerUnit * CostSlack);
        private readonly Dictionary<HomeKey, Reach> reached = new Dictionary<HomeKey, Reach>();
        private readonly Dictionary<HomeKey, Dictionary<Entity, float>> wantedMany = new Dictionary<HomeKey, Dictionary<Entity, float>>();
        // The fastest trips seen by distance, from every answer.
        public readonly SpatialDemand.Core.SpeedCurve Speeds = new SpatialDemand.Core.SpeedCurve();
        private readonly Queue<(HomeKey Key, bool Together)> lineMany = new Queue<(HomeKey, bool)>();
        private readonly Dictionary<Entity, ManyAsked> waitingMany = new Dictionary<Entity, ManyAsked>();
        private readonly Stack<Entity> spareMany = new Stack<Entity>();
        private bool madeMany;
        private PathfindQueueSystem pathQueue = null!;
        private PrefabSystem prefabs = null!;
        private long loggedChanges;
        private long askedMany, answeredMany, placesMany, resultsMany, reachedMany, gaveUpMany, waitFramesMany;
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
            pathQueue = World.GetOrCreateSystemManaged<PathfindQueueSystem>();
            prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            economyQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        // Whether it is the morning rush, when searches are sent.
        public bool Rush => (Mod.Settings?.TravelAnyHour ?? false) || !economyQuery.IsEmptyIgnoreFilter &&
            SpatialDemand.Core.JobChoice.RushHour(time.normalizedTime, economyQuery.GetSingleton<EconomyParameterData>().m_WorkDayStart);

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            known.Clear(); waiting.Clear(); busy.Clear(); inLine.Clear(); leftFromSave.Clear(); spare.Clear(); made = false;
            reached.Clear(); wantedMany.Clear(); lineMany.Clear(); waitingMany.Clear(); spareMany.Clear(); madeMany = false;
        }

        public void SetDefaults(Context context) => leftFromSave.Clear();

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            var live = waiting.Keys.Concat(spare).Concat(waitingMany.Keys).Concat(spareMany).Where(e => em.Exists(e)).ToList();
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
                if (em.Exists(e) && em.HasComponent<PathInformation>(e) && em.GetComponentCount(e) <= 2) em.DestroyEntity(e);
            leftFromSave.Clear();
            if (!Wanted_)
            {
                if (made)
                {
                    foreach (var e in waiting.Keys.Concat(spare)) if (em.Exists(e)) em.DestroyEntity(e);
                    waiting.Clear(); spare.Clear(); made = false;
                }
                if (madeMany)
                {
                    foreach (var e in waitingMany.Keys.Concat(spareMany)) if (em.Exists(e)) em.DestroyEntity(e);
                    waitingMany.Clear(); spareMany.Clear(); madeMany = false;
                }
                known.Clear(); busy.Clear(); inLine.Clear();
                reached.Clear(); wantedMany.Clear(); lineMany.Clear();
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
            WorkMany(frame);
            if (unchecked(frame - lastSummary) >= 16384)
            {
                lastSummary = frame;
                foreach (var old in reached.Where(kv => unchecked(frame - kv.Value.Frame) >= DropFrames).Select(kv => kv.Key).ToList()) reached.Remove(old);
                if (askedMany > 0)
                    Mod.Log.Info($"travel times, one search a person: {reached.Count} homes known; asked the game {askedMany} times for {placesMany} places in all, answered {answeredMany} " +
                                 $"with {resultsMany} results ({reachedMany} places reached), gave up on {gaveUpMany}; an answer took {(answeredMany > 0 ? waitFramesMany / (double)answeredMany : 0):F0} frames on average; " +
                                 $"{waitingMany.Count} waiting, {lineMany.Count} homes in line; fastest taken (km/h) at 1, 2, 5, 10, 20 km: " +
                                 string.Join(", ", new[] { 1000, 2000, 5000, 10000, 20000 }.Select(m => (Speeds.Speed(m) * 3.6).ToString("F0"))) + $" from {Speeds.Trips} trips ({Speeds.Faster} of them faster than 200 km/h), {Speeds.Steps} steps");
                if (Speeds.Changes != loggedChanges)
                {
                    loggedChanges = Speeds.Changes;
                    foreach (var (metres, speed, about) in Speeds.StepList())
                        Mod.Log.Info($"speed-curve step from {metres:F0} m: {speed * 3.6:F0} km/h; {about}");
                }
                foreach (var old in known.Where(kv => unchecked(frame - kv.Value.Frame) >= DropFrames).Select(kv => kv.Key).ToList()) known.Remove(old);
                Mod.Log.Info($"travel times (time of day {time.normalizedTime * 24:F1} h{(Rush ? ", rush" : "")}): {known.Count} pairs of streets known; asked the game {asked} times, answered {answered} ({none} with no route), gave up on {gaveUp}; " +
                             $"an answer took {(answered > 0 ? waitFrames / (double)answered : 0):F0} frames on average; {waiting.Count} waiting, {inLine.Count} in line");
            }
        }

        // One search a person: the times from a home to each of these buildings, in the
        // game's commute units, searched as far as the time given (at most MaxUnits); a
        // building missing from the answer is further than that, or has no route. False
        // where they are not all known yet: the missing ones are then put in line.
        public bool TryGetMany(Entity homeBuilding, IReadOnlyCollection<Entity> buildings, bool car, float withinUnits, out Dictionary<Entity, float> units)
        {
            var key = new HomeKey { Home = homeBuilding, Car = car };
            uint frame = simulation.frameIndex;
            float cost = SearchCost(withinUnits);
            reached.TryGetValue(key, out var reach);
            units = reach?.Units ?? new Dictionary<Entity, float>();
            if (buildings.Count == 0) return true;
            bool Known(Entity b) => reach != null && reach.Asked.TryGetValue(b, out var a) && a.Cost >= cost * 0.999f;
            if (buildings.All(Known))
            {
                // Answers half a day old are asked for again, each as far as before.
                foreach (var kv in reach!.Asked)
                    if (unchecked(frame - kv.Value.Frame) >= RefreshFrames) LineMany(key, kv.Key, kv.Value.Cost);
                return true;
            }
            foreach (var b in buildings) if (!Known(b)) LineMany(key, b, cost);
            return false;
        }

        // These buildings timed together by one search, so that every time compared comes
        // from the same moment's traffic: from the last such search where it covered them
        // all and spread as far as asked, half a day old at most (an older one is still
        // used while it is asked for again). False until there is one.
        public bool TryGetTogether(Entity homeBuilding, IReadOnlyCollection<Entity> buildings, bool car, float withinUnits, out Dictionary<Entity, float> units)
        {
            var key = new HomeKey { Home = homeBuilding, Car = car };
            uint frame = simulation.frameIndex;
            float cost = SearchCost(withinUnits);
            reached.TryGetValue(key, out var reach);
            var last = reach?.Together;
            units = last?.Units ?? new Dictionary<Entity, float>();
            if (buildings.Count == 0) return true;
            bool covers = last != null && last.Cost >= cost * 0.999f && buildings.All(b => last.Places.Contains(b));
            if (covers && unchecked(frame - last!.Frame) < RefreshFrames) return true;
            // One such search a home at a time.
            if (togetherAsked.Contains(key)) return covers;
            if (!wantedTogether.TryGetValue(key, out var want))
            {
                if (lineMany.Count >= MaxInLine) return covers;
                lineMany.Enqueue((key, true));
                want = (new HashSet<Entity>(), 0f);
            }
            want.Places.UnionWith(buildings);
            want.Cost = Math.Max(want.Cost, cost);
            wantedTogether[key] = want;
            return covers;
        }

        private void LineMany(HomeKey key, Entity building, float cost)
        {
            if (!wantedMany.TryGetValue(key, out var set))
            {
                if (lineMany.Count >= MaxInLine) return;
                set = new Dictionary<Entity, float>();
                wantedMany[key] = set;
                lineMany.Enqueue((key, false));
            }
            if (!set.TryGetValue(building, out float was) || was < cost) set[building] = cost;
        }

        private void WorkMany(uint frame)
        {
            var em = EntityManager;
            if (waitingMany.Count > 0)
            {
                em.CompleteDependencyBeforeRO<PathInformation>();
                List<Entity>? done = null;
                foreach (var kv in waitingMany)
                {
                    var e = kv.Key;
                    bool gone = !em.Exists(e);
                    var info = gone ? default : em.GetComponentData<PathInformation>(e);
                    bool pending = !gone && (info.m_State & PathFlags.Pending) != 0;
                    if (pending && unchecked(frame - kv.Value.Frame) < GiveUpFrames) continue;
                    var asked = kv.Value;
                    if (!reached.TryGetValue(asked.Key, out var reach)) reached[asked.Key] = reach = new Reach();
                    reach.Frame = frame;
                    // What this search found: the quickest result for each place.
                    var got = new Dictionary<Entity, float>();
                    // The quickest result's route length and ways of travel, for the log.
                    var route = new Dictionary<Entity, (float Metres, PathMethod Methods)>();
                    if (pending || gone) gaveUpMany++;
                    else
                    {
                        answeredMany++;
                        waitFramesMany += unchecked(frame - asked.Frame);
                        foreach (var r in em.GetBuffer<PathInformations>(e, true))
                        {
                            if (r.m_Destination == Entity.Null || r.m_Distance < 0 || (r.m_State & PathFlags.Failed) != 0) continue;
                            resultsMany++;
                            if (!got.TryGetValue(r.m_Destination, out float was) || r.m_Duration < was)
                            {
                                got[r.m_Destination] = r.m_Duration;
                                route[r.m_Destination] = (r.m_Distance, r.m_Methods);
                            }
                        }
                        reachedMany += got.Count;
                        // The fastest trip to each place, by its straight-line distance.
                        if (em.Exists(asked.Key.Home) && em.HasComponent<Game.Objects.Transform>(asked.Key.Home))
                        {
                            var from = em.GetComponentData<Game.Objects.Transform>(asked.Key.Home).m_Position.xz;
                            // A place on the home's own street is reached at next to no
                            // cost by the search and says nothing of speed.
                            var street = em.HasComponent<Building>(asked.Key.Home) ? em.GetComponentData<Building>(asked.Key.Home).m_RoadEdge : Entity.Null;
                            foreach (var g in got)
                                if (em.Exists(g.Key) && em.HasComponent<Game.Objects.Transform>(g.Key) &&
                                    !(street != Entity.Null && em.HasComponent<Building>(g.Key) && em.GetComponentData<Building>(g.Key).m_RoadEdge == street))
                                {
                                    var to = em.GetComponentData<Game.Objects.Transform>(g.Key).m_Position.xz;
                                    var home = asked.Key.Home; var place = g.Key; float units = g.Value;
                                    var way = route[place];
                                    Speeds.Add(math.distance(from, to), units, () => AboutTrip(home, from, place, to, units) +
                                        $"; route {way.Metres:F0} m ({way.Metres / Math.Max(1e-3f, units) * 3.6f:F0} km/h along it) by {way.Methods}");
                                }
                        }
                    }
                    if (asked.Together) togetherAsked.Remove(asked.Key);
                    if (!asked.Together)
                    {
                        // The answer replaces what was known of the places it was asked
                        // for and keeps the rest; one given up on counts as no route for now.
                        foreach (var b in asked.Places)
                        {
                            reach.Asked[b] = new Ask { Cost = asked.Cost, Frame = frame };
                            if (got.TryGetValue(b, out float u)) reach.Units[b] = u; else reach.Units.Remove(b);
                        }
                    }
                    else
                    {
                        // Kept as one set of times; a place it found is also known for any
                        // later search, one it did not find is left as it was (this search
                        // may not have spread as far as the one before).
                        reach.Together = new Together { Places = new HashSet<Entity>(asked.Places), Units = got, Cost = asked.Cost, Frame = frame };
                        foreach (var g in got)
                        {
                            float cost = reach.Asked.TryGetValue(g.Key, out var old) ? Math.Max(old.Cost, asked.Cost) : asked.Cost;
                            reach.Asked[g.Key] = new Ask { Cost = cost, Frame = frame };
                            reach.Units[g.Key] = g.Value;
                        }
                    }
                    (done ??= new List<Entity>()).Add(e);
                }
                if (done != null)
                    foreach (var e in done) { waitingMany.Remove(e); if (em.Exists(e)) spareMany.Push(e); }
            }
            if (lineMany.Count > 0 && !madeMany)
            {
                for (int i = 0; i < MaxWaitingMany; i++)
                {
                    var e = em.CreateEntity();
                    em.AddComponentData(e, default(PathInformation));
                    em.AddBuffer<PathInformations>(e);
                    spareMany.Push(e);
                }
                madeMany = true;
            }
            if (lineMany.Count == 0 || spareMany.Count == 0 || !Rush) return;
            em.CompleteDependencyBeforeRW<PathInformation>();
            for (int now = 0; lineMany.Count > 0 && spareMany.Count > 0 && now < MaxAskedManyPerUpdate; now++)
            {
                var (key, together) = lineMany.Dequeue();
                List<Entity> list;
                float cost;
                if (!together)
                {
                    if (!wantedMany.TryGetValue(key, out var places)) continue;
                    wantedMany.Remove(key);
                    if (!em.Exists(key.Home)) continue;
                    list = places.Keys.Where(b => em.Exists(b)).ToList();
                    // One search for them all, as far as the furthest asked for.
                    cost = list.Count > 0 ? list.Max(b => places[b]) : 0;
                }
                else
                {
                    if (!wantedTogether.TryGetValue(key, out var set)) continue;
                    wantedTogether.Remove(key);
                    if (!em.Exists(key.Home)) continue;
                    list = set.Places.Where(b => em.Exists(b)).ToList();
                    cost = set.Cost;
                }
                var action = Many(key.Home, list, key.Car, cost, out int ends);
                if (ends == 0)
                {
                    action.Dispose();
                    if (!reached.TryGetValue(key, out var none)) reached[key] = none = new Reach();
                    none.Frame = frame;
                    if (together) none.Together = new Together { Places = new HashSet<Entity>(list), Cost = cost, Frame = frame };
                    else foreach (var b in list) { none.Units.Remove(b); none.Asked[b] = new Ask { Cost = cost, Frame = frame }; }
                    continue;
                }
                var request = spareMany.Pop();
                em.SetComponentData(request, new PathInformation { m_State = PathFlags.Pending });
                var buffer = em.GetBuffer<PathInformations>(request);
                buffer.Clear();
                buffer.Add(new PathInformations { m_State = PathFlags.Pending });
                pathQueue.Enqueue(action, request, default, frame + 256, this);
                waitingMany[request] = new ManyAsked { Key = key, Places = list, Cost = cost, Frame = frame, Together = together };
                if (together) togetherAsked.Add(key);
                askedMany++;
                placesMany += list.Count;
            }
        }

        // Where a building meets its street: the point the game keeps for it on the street.
        private bool Front(Entity building, out float2 front)
        {
            front = default;
            var em = EntityManager;
            if (!em.HasComponent<Building>(building)) return false;
            var b = em.GetComponentData<Building>(building);
            if (b.m_RoadEdge == Entity.Null || !em.HasComponent<Game.Net.Curve>(b.m_RoadEdge)) return false;
            front = Colossal.Mathematics.MathUtils.Position(em.GetComponentData<Game.Net.Curve>(b.m_RoadEdge).m_Bezier, b.m_CurvePosition).xz;
            return true;
        }

        private string Name(Entity e)
        {
            var em = EntityManager;
            if (!em.HasComponent<PrefabRef>(e)) return "?";
            var prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
            return prefabs.TryGetPrefab(prefab, out PrefabBase p) ? p.name : "?";
        }

        // A trip that set a step of the speed curve, for the log: how far apart the
        // buildings and their street fronts are, and what the buildings are.
        private string AboutTrip(Entity home, float2 homeAt, Entity place, float2 placeAt, float units)
        {
            string fronts = Front(home, out var hf) && Front(place, out var pf)
                ? $"{math.distance(hf, pf):F0} m between their street fronts (home {math.distance(homeAt, hf):F0} m from its front, place {math.distance(placeAt, pf):F0} m from its)"
                : "no street front known";
            return $"{math.distance(homeAt, placeAt):F0} m apart in {units:F0} units, {fronts}; home {home.Index} {Name(home)}, place {place.Index} {Name(place)}";
        }

        // The lanes in front of a building, as targets for the game's search: every car
        // lane (where a car is used) and pavement of the street it stands on, at the point
        // nearest the building. The game does much the same for a simplified search.
        private void FrontLanes(Entity building, bool car, Entity target, ref UnsafeList<PathTarget> into)
        {
            var em = EntityManager;
            if (!em.Exists(building) || !em.HasComponent<Building>(building) || !em.HasComponent<Game.Objects.Transform>(building)) return;
            var street = em.GetComponentData<Building>(building).m_RoadEdge;
            if (street == Entity.Null || !em.HasBuffer<Game.Net.SubLane>(street)) return;
            var at = em.GetComponentData<Game.Objects.Transform>(building).m_Position.xz;
            foreach (var sub in em.GetBuffer<Game.Net.SubLane>(street, true))
            {
                var lane = sub.m_SubLane;
                // Lanes behind an access restriction are left out, as the game's own
                // setup leaves them out: one search takes one kind of restriction at most.
                bool walk = em.HasComponent<Game.Net.PedestrianLane>(lane) && em.GetComponentData<Game.Net.PedestrianLane>(lane).m_AccessRestriction == Entity.Null;
                bool drive = car && em.HasComponent<Game.Net.CarLane>(lane) && em.GetComponentData<Game.Net.CarLane>(lane).m_AccessRestriction == Entity.Null;
                if ((!walk && !drive) || !em.HasComponent<Game.Net.Curve>(lane)) continue;
                var curve = em.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
                var a = curve.a.xz; var d = curve.d.xz - a;
                float t = math.saturate(math.dot(at - a, d) / math.max(1e-3f, math.lengthsq(d)));
                into.Add(new PathTarget(target, lane, t, 0f));
            }
        }

        // One search from a home to many buildings, asked for every result it can reach.
        private PathfindAction Many(Entity home, List<Entity> buildings, bool car, float cost, out int ends)
        {
            var item = Item(Entity.Null, home, home, car);
            var parameters = item.m_Parameters;
            parameters.m_PathfindFlags |= PathfindFlags.MultipleDestinations;
            parameters.m_MaxCost = cost;
            var starts = new UnsafeList<PathTarget>(8, Allocator.Temp);
            var finish = new UnsafeList<PathTarget>(Math.Max(8, buildings.Count * 4), Allocator.Temp);
            FrontLanes(home, car, home, ref starts);
            foreach (var b in buildings) FrontLanes(b, car, b, ref finish);
            ends = starts.Length == 0 ? 0 : finish.Length;
            parameters.m_MaxResultCount = Math.Min(MaxResults, Math.Max(1, finish.Length));
            var action = new PathfindAction(starts.Length, finish.Length, Allocator.Persistent, parameters, SetupTargetType.CurrentLocation, SetupTargetType.CurrentLocation);
            for (int i = 0; i < starts.Length; i++) action.data.m_StartTargets[i] = starts[i];
            for (int i = 0; i < finish.Length; i++) action.data.m_EndTargets[i] = finish[i];
            starts.Dispose(); finish.Dispose();
            return action;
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
