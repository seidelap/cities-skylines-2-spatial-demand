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
        private struct ManyAsked { public HomeKey Key; public List<Entity> Places; public float Cost; public uint Frame; public bool Together; public Entity[]? Row; }
        // Rows: one search from a building to a fixed list of places, kept only as one time
        // a place in the list's order (NaN for one not reached). The commute table asks
        // for these, from a workplace to a home on every home street; a city has thousands,
        // so nothing else is kept for them.
        private sealed class RowAnswer { public float[] Units = Array.Empty<float>(); public uint Frame; }
        private readonly Dictionary<HomeKey, RowAnswer> rowAnswers = new Dictionary<HomeKey, RowAnswer>();
        private readonly Dictionary<HomeKey, Entity[]> wantedRows = new Dictionary<HomeKey, Entity[]>();
        private readonly HashSet<HomeKey> rowsBusy = new HashSet<HomeKey>();
        private long askedRows, answeredRows;
        private readonly Dictionary<HomeKey, (HashSet<Entity> Places, float Cost)> wantedTogether = new Dictionary<HomeKey, (HashSet<Entity>, float)>();
        private readonly HashSet<HomeKey> togetherAsked = new HashSet<HomeKey>();
        // A search from a workplace to every home street returns a result for each lane in
        // front of each home: a few for every street, and a large city has thousands.
        private const int MaxWaitingMany = 64, MaxAskedManyPerUpdate = 16, MaxResults = 65536;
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
        // The highest speed limit of any road cars may use, or any track, in the city, in
        // metres a commute unit: no trip goes faster in a straight line, give or take short
        // links. Lanes for aircraft and boats only are left out (a runway's is 1,000 km/h).
        public double FastestLimit { get; private set; }
        private double fastestRoad, fastestTrack;
        private string fastestRoadPrefab = "";
        public double FloorUnits(double metres)
        {
            if (!(FastestLimit > 0)) ReadFastestLimit();
            return SpatialDemand.Core.JobChoice.FloorUnits(metres, FastestLimit);
        }
        private EntityQuery carLanes, trackLanes;
        // What is in line: a person's places (0), places timed together (1), or a row (2).
        private readonly Queue<(HomeKey Key, int Kind)> lineMany = new Queue<(HomeKey, int)>();
        private readonly Dictionary<Entity, ManyAsked> waitingMany = new Dictionary<Entity, ManyAsked>();
        private readonly Stack<Entity> spareMany = new Stack<Entity>();
        private bool madeMany;
        private PathfindQueueSystem pathQueue = null!;
        private long askedMany, answeredMany, placesMany, resultsMany, reachedMany, gaveUpMany, waitFramesMany;
        private readonly HashSet<Key> busy = new HashSet<Key>();
        private readonly Queue<Wanted> inLine = new Queue<Wanted>();
        private readonly List<Entity> leftFromSave = new List<Entity>();
        private long asked, answered, none, gaveUp, waitFrames;
        private uint lastSummary;

        // Whether anything uses it: it asks the game for nothing otherwise. Job choice,
        // home choice and the market land value check (through the commute table) do.
        private static bool Wanted_ => Mod.Settings != null && (Mod.Settings.JobChoice != SpatialDemand.Core.CapabilityMode.Off ||
            Mod.Settings.HomeChoice != SpatialDemand.Core.CapabilityMode.Off || Mod.Settings.MarketLandValue != SpatialDemand.Core.CapabilityMode.Off);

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
            carLanes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.CarLane>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>());
            trackLanes = GetEntityQuery(ComponentType.ReadOnly<Game.Net.TrackLane>(), ComponentType.Exclude<Deleted>());
            economyQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        // Whether it is the morning rush, when searches are sent.
        public bool Rush => (Mod.Settings?.TravelAnyHour ?? false) || !economyQuery.IsEmptyIgnoreFilter &&
            SpatialDemand.Core.JobChoice.RushHour(time.normalizedTime, economyQuery.GetSingleton<EconomyParameterData>().m_WorkDayStart);

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            FastestLimit = 0;
            known.Clear(); waiting.Clear(); busy.Clear(); inLine.Clear(); leftFromSave.Clear(); spare.Clear(); made = false;
            reached.Clear(); wantedMany.Clear(); lineMany.Clear(); waitingMany.Clear(); spareMany.Clear(); madeMany = false;
            rowAnswers.Clear(); wantedRows.Clear(); rowsBusy.Clear(); askedRows = answeredRows = 0;
            askedMany = answeredMany = placesMany = resultsMany = reachedMany = gaveUpMany = waitFramesMany = 0;
            asked = answered = none = gaveUp = waitFrames = 0;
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
                Mod.Log.Error(error, "travel times stopped; job choice, home choice and the land value check see no travel times");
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
                rowAnswers.Clear(); wantedRows.Clear(); rowsBusy.Clear();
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
                if (askedRows > 0)
                    Mod.Log.Info($"travel times, rows: {rowAnswers.Count} kept, {rowAnswers.Values.Sum(a => (long)a.Units.Length)} times in all; asked {askedRows}, answered {answeredRows}; {rowsBusy.Count} asked and not answered yet");
                if (askedMany > 0)
                    Mod.Log.Info($"travel times, one search a person: {reached.Count} homes known; asked the game {askedMany} times for {placesMany} places in all, answered {answeredMany} " +
                                 $"with {resultsMany} results ({reachedMany} places reached), gave up on {gaveUpMany}; an answer took {(answeredMany > 0 ? waitFramesMany / (double)answeredMany : 0):F0} frames on average; " +
                                 $"{waitingMany.Count} waiting, {lineMany.Count} homes in line; top speed limit {FastestLimit * 3.6:F0} km/h (roads {fastestRoad * 3.6:F0} on {fastestRoadPrefab}, tracks {fastestTrack * 3.6:F0})");
                ReadFastestLimit();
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
                lineMany.Enqueue((key, 1));
                want = (new HashSet<Entity>(), 0f);
            }
            want.Places.UnionWith(buildings);
            want.Cost = Math.Max(want.Cost, cost);
            wantedTogether[key] = want;
            return covers;
        }

        // A row: the times from a building to each of these places, in their order, searched
        // as far as MaxUnits; NaN where a place was not reached. Units is the last answer
        // (which may be for a shorter list, from before places were added); null until there
        // is one. An answer half a day old, or for fewer places, is asked for again while
        // the old one goes on being used. The list must not be changed after it is given.
        public bool TryGetRow(Entity fromBuilding, Entity[] places, bool car, out float[]? units)
        {
            var key = new HomeKey { Home = fromBuilding, Car = car };
            uint frame = simulation.frameIndex;
            rowAnswers.TryGetValue(key, out var answer);
            units = answer?.Units;
            bool current = answer != null && unchecked(frame - answer.Frame) < RefreshFrames && answer.Units.Length >= places.Length;
            if (!current && !rowsBusy.Contains(key) && lineMany.Count < MaxInLine)
            {
                rowsBusy.Add(key);
                wantedRows[key] = places;
                lineMany.Enqueue((key, 2));
            }
            return units != null;
        }

        private void LineMany(HomeKey key, Entity building, float cost)
        {
            if (!wantedMany.TryGetValue(key, out var set))
            {
                if (lineMany.Count >= MaxInLine) return;
                set = new Dictionary<Entity, float>();
                wantedMany[key] = set;
                lineMany.Enqueue((key, 0));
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
                    if (asked.Row != null)
                    {
                        rowsBusy.Remove(asked.Key);
                        if (!pending && !gone)
                        {
                            answeredMany++; answeredRows++;
                            waitFramesMany += unchecked(frame - asked.Frame);
                            var index = new Dictionary<Entity, int>(asked.Row.Length);
                            for (int i = 0; i < asked.Row.Length; i++) index[asked.Row[i]] = i;
                            var units = new float[asked.Row.Length];
                            for (int i = 0; i < units.Length; i++) units[i] = float.NaN;
                            foreach (var r in em.GetBuffer<PathInformations>(e, true))
                            {
                                if (r.m_Destination == Entity.Null || r.m_Distance < 0 || (r.m_State & PathFlags.Failed) != 0) continue;
                                resultsMany++;
                                if (index.TryGetValue(r.m_Destination, out int at) && !(units[at] <= r.m_Duration)) units[at] = r.m_Duration;
                            }
                            rowAnswers[asked.Key] = new RowAnswer { Units = units, Frame = frame };
                        }
                        else gaveUpMany++;
                        (done ??= new List<Entity>()).Add(e);
                        continue;
                    }
                    if (!reached.TryGetValue(asked.Key, out var reach)) reached[asked.Key] = reach = new Reach();
                    reach.Frame = frame;
                    // What this search found: the quickest result for each place.
                    var got = new Dictionary<Entity, float>();
                    if (pending || gone) gaveUpMany++;
                    else
                    {
                        answeredMany++;
                        waitFramesMany += unchecked(frame - asked.Frame);
                        foreach (var r in em.GetBuffer<PathInformations>(e, true))
                        {
                            if (r.m_Destination == Entity.Null || r.m_Distance < 0 || (r.m_State & PathFlags.Failed) != 0) continue;
                            resultsMany++;
                            if (!got.TryGetValue(r.m_Destination, out float was) || r.m_Duration < was) got[r.m_Destination] = r.m_Duration;
                        }
                        reachedMany += got.Count;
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
                var (key, kind) = lineMany.Dequeue();
                bool together = kind == 1;
                List<Entity> list;
                float cost;
                Entity[]? row = null;
                if (kind == 2)
                {
                    if (!wantedRows.TryGetValue(key, out row)) { rowsBusy.Remove(key); continue; }
                    wantedRows.Remove(key);
                    if (!em.Exists(key.Home)) { rowsBusy.Remove(key); continue; }
                    // Places gone since are left out of the search; they keep their slot.
                    list = new List<Entity>(row.Length);
                    foreach (var b in row) if (em.Exists(b)) list.Add(b);
                    cost = MaxSearchCost;
                }
                else if (!together)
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
                if (ends == 0 && row != null)
                {
                    // Nowhere to start from: every place counts as not reached.
                    action.Dispose();
                    rowsBusy.Remove(key);
                    var none = new float[row.Length];
                    for (int i = 0; i < none.Length; i++) none[i] = float.NaN;
                    rowAnswers[key] = new RowAnswer { Units = none, Frame = frame };
                    continue;
                }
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
                waitingMany[request] = new ManyAsked { Key = key, Places = row != null ? new List<Entity>() : list, Cost = cost, Frame = frame, Together = together, Row = row };
                if (row != null) askedRows++;
                if (together) togetherAsked.Add(key);
                askedMany++;
                placesMany += list.Count;
            }
        }

        // Reads the highest speed limit again: at load, and with each summary, as roads change.
        private void ReadFastestLimit()
        {
            float road = 0, track = 0;
            var em = EntityManager;
            var forCars = new Dictionary<Entity, bool>();
            Entity top = Entity.Null;
            using (var lanes = carLanes.ToComponentDataArray<Game.Net.CarLane>(Allocator.Temp))
            using (var prefabs = carLanes.ToComponentDataArray<PrefabRef>(Allocator.Temp))
                for (int i = 0; i < lanes.Length; i++)
                {
                    var prefab = prefabs[i].m_Prefab;
                    if (!forCars.TryGetValue(prefab, out bool cars))
                        forCars[prefab] = cars = em.HasComponent<CarLaneData>(prefab) && (em.GetComponentData<CarLaneData>(prefab).m_RoadTypes & Game.Net.RoadTypes.Car) != 0;
                    if (cars && lanes[i].m_SpeedLimit > road) { road = lanes[i].m_SpeedLimit; top = prefab; }
                }
            using (var lanes = trackLanes.ToComponentDataArray<Game.Net.TrackLane>(Allocator.Temp))
                foreach (var l in lanes) track = math.max(track, l.m_SpeedLimit);
            fastestRoad = road; fastestTrack = track;
            fastestRoadPrefab = top != Entity.Null && World.GetOrCreateSystemManaged<PrefabSystem>().TryGetPrefab(top, out PrefabBase p) ? p.name : "?";
            FastestLimit = math.max(road, track);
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
