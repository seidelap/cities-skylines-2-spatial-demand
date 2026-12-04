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
    // at the same time. It also takes a few streets at the city's edge as landmarks and
    // measures how close the lower bound they give comes to the direct search; and, for
    // some homes, how many of 30 workplaces would need an exact search to be sure of the
    // best, with via points bounding from above and landmarks from below; the via points
    // are tried as landmarks too, which needs the trips to and from them in the other
    // direction as well. It writes the
    // result to the log and changes nothing.
    public partial class ViaSurveySystem : GameSystemBase, IDefaultSerializable
    {
        private const int SaveFormat = 1;
        private const int Sampled = 800, Testing = 200, MostVias = 64, TriedVias = 32;
        private const int Landmarks = 8, Homes = 20, Candidates = 30, NearestAlways = 5;
        private const int Pool = 256, AskedPerUpdate = 64;
        private const float FarEnough = 1000f, NearAnEnd = 600f;
        private const uint GiveUpFrames = 8192;

        private enum Stage { Waiting, Routes, Legs, Checks, Done }

        private sealed class Trip
        {
            public Entity Home, Work;
            public float Distance;
            public PathInformation Direct;
            public bool Drove;
            public HashSet<Entity> Streets = new HashSet<Entity>();
            // Cost and time for each via, to it and from it; NaN where no route.
            public float2[] To = Array.Empty<float2>(), From = Array.Empty<float2>();
            // Cost from each via to the home, and from work to each via: for the via
            // points used as landmarks.
            public double[] ViaToHome = Array.Empty<double>(), WorkToVia = Array.Empty<double>();
            // Cost from each landmark to the home and to work, and from each to the landmark.
            public double[] LandmarkToHome = Array.Empty<double>(), HomeToLandmark = Array.Empty<double>(),
                            LandmarkToWork = Array.Empty<double>(), WorkToLandmark = Array.Empty<double>();
            // This home's cost to other trips' workplaces, by their place in the test list.
            public Dictionary<int, double> ToWorkOf = new Dictionary<int, double>();
            // For a trip whose cheapest via came in under the direct search: that via, the
            // direct search again without the search's guess of the way ahead, and where
            // the car is heading at the end of the first leg and the start of the second.
            public int BestVia = -1;
            public PathInformation Exhaustive;
            public bool ExhaustiveDone;
            public PathMethod FirstLegMethods, SecondLegMethods;
            public Entity ArriveLane, LeaveLane;
            public float2 ArriveHeading, LeaveHeading;
        }

        private enum Kind { Direct, Via, Landmark, Pair, Check }

        // Via: leg 0 home to the via, 1 via to work, 2 via to home, 3 work to via. Landmark: leg 0 landmark to home, 1 home to
        // landmark, 2 landmark to work, 3 work to landmark. Pair: from this home to the
        // workplace of the test trip numbered Index.
        private struct Ask { public Trip Trip; public Kind Kind; public int Index, Leg; public uint Frame; }

        private PathfindSetupSystem setup = null!;
        private SimulationSystem simulation = null!;
        private EntityQuery workers;
        private Stage stage;
        private readonly List<Trip> training = new List<Trip>(), testing = new List<Trip>();
        private List<Entity> vias = new List<Entity>(), landmarks = new List<Entity>();
        private EntityQuery roads;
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
            roads = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Net.Road>(), ComponentType.ReadOnly<Game.Net.Edge>(), ComponentType.ReadOnly<Game.Net.Curve>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            stage = Stage.Waiting;
            training.Clear(); testing.Clear(); vias.Clear(); landmarks.Clear(); inLine.Clear(); waiting.Clear(); spare.Clear(); leftFromSave.Clear();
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
                if (stage == Stage.Routes || stage == Stage.Legs || stage == Stage.Checks) { Finish(); stage = Stage.Waiting; }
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
                foreach (var t in training) inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Direct });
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
            else if (stage == Stage.Legs)
            {
                foreach (var t in Under())
                    for (int leg = 0; leg < 3; leg++) inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Check, Leg = leg });
                stage = Stage.Checks;
            }
            else { Report(frame); ReportChecks(); Finish(); stage = Stage.Done; }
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
                Entity from = trip.Home, to = trip.Work;
                bool fromStreet = false, toStreet = false;
                switch (ask.Kind)
                {
                    case Kind.Via:
                        var via = vias[ask.Index];
                        switch (ask.Leg)
                        {
                            case 0: to = via; toStreet = true; break;
                            case 1: from = via; fromStreet = true; break;
                            case 2: from = via; fromStreet = true; to = trip.Home; break;
                            default: from = trip.Work; to = via; toStreet = true; break;
                        }
                        break;
                    case Kind.Landmark:
                        var mark = landmarks[ask.Index];
                        var place = ask.Leg < 2 ? trip.Home : trip.Work;
                        if (ask.Leg % 2 == 0) { from = mark; fromStreet = true; to = place; }
                        else { from = place; to = mark; toStreet = true; }
                        break;
                    case Kind.Pair:
                        to = testing[ask.Index].Work;
                        break;
                    case Kind.Check:
                        // Leg 0: direct, searched exhaustively; 1 and 2: the two legs
                        // through the best via, with their routes.
                        if (ask.Leg == 1) { to = vias[trip.BestVia]; toStreet = true; }
                        if (ask.Leg == 2) { from = vias[trip.BestVia]; fromStreet = true; }
                        break;
                }
                if (!em.Exists(from) || !em.Exists(to)) continue;
                var request = spare.Pop();
                em.SetComponentData(request, new PathInformation { m_State = PathFlags.Pending });
                em.GetBuffer<PathElement>(request).Clear();
                queue.Enqueue(TravelTimeService.Item(request, from, to, true,
                    wantRoute: ask.Kind == Kind.Direct || (ask.Kind == Kind.Check && ask.Leg > 0), fromStreet: fromStreet, toStreet: toStreet,
                    extra: ask.Kind == Kind.Check && ask.Leg == 0 ? PathfindFlags.NoHeuristics : 0));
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
                double cost = route ? info.m_TotalCost : double.NaN;
                if (ask.Kind == Kind.Via && ask.Leg < 2)
                    (ask.Leg == 0 ? trip.To : trip.From)[ask.Index] = route ? new float2(info.m_TotalCost, info.m_Duration) : new float2(float.NaN, float.NaN);
                else if (ask.Kind == Kind.Via)
                    (ask.Leg == 2 ? trip.ViaToHome : trip.WorkToVia)[ask.Index] = cost;
                else if (ask.Kind == Kind.Landmark)
                    (ask.Leg == 0 ? trip.LandmarkToHome : ask.Leg == 1 ? trip.HomeToLandmark : ask.Leg == 2 ? trip.LandmarkToWork : trip.WorkToLandmark)[ask.Index] = cost;
                else if (ask.Kind == Kind.Pair)
                    trip.ToWorkOf[ask.Index] = cost;
                else if (ask.Kind == Kind.Check)
                {
                    if (ask.Leg == 0) { trip.Exhaustive = route ? info : new PathInformation { m_TotalCost = float.NaN }; trip.ExhaustiveDone = true; }
                    else if (route)
                    {
                        var path = em.GetBuffer<PathElement>(kv.Key, true);
                        if (ask.Leg == 1) { trip.FirstLegMethods = info.m_Methods; if (path.Length > 0) Heading(path[path.Length - 1], out trip.ArriveLane, out trip.ArriveHeading); }
                        else { trip.SecondLegMethods = info.m_Methods; if (path.Length > 0) Heading(path[0], out trip.LeaveLane, out trip.LeaveHeading); }
                    }
                }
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

        // The lane of a route's element and the way along it the route goes.
        private void Heading(PathElement element, out Entity lane, out float2 heading)
        {
            var em = EntityManager;
            lane = element.m_Target;
            heading = float2.zero;
            if (!em.Exists(lane) || !em.HasComponent<Game.Net.Curve>(lane)) return;
            var curve = em.GetComponentData<Game.Net.Curve>(lane).m_Bezier;
            float sign = element.m_TargetDelta.y >= element.m_TargetDelta.x ? 1 : -1;
            heading = math.normalizesafe((curve.d.xz - curve.a.xz) * sign);
        }

        // Trips whose cheapest via came in more than 2% under the direct search, for the
        // checks of why.
        private List<Trip> Under() => testing.Where(t => t.Drove && t.Direct.m_TotalCost > 0 && t.To.Length > 0).Where(t =>
        {
            int best = -1; float least = float.MaxValue;
            for (int v = 0; v < Math.Min(t.To.Length, t.From.Length); v++)
            {
                float c = t.To[v].x + t.From[v].x;
                if (c < least) { least = c; best = v; }
            }
            t.BestVia = best;
            return best >= 0 && least < 0.98f * t.Direct.m_TotalCost;
        }).ToList();

        private void ReportChecks()
        {
            var em = EntityManager;
            var under = testing.Where(t => t.ExhaustiveDone).ToList();
            if (under.Count == 0) { Mod.Log.Info("via-survey: no trip's via cost came in under its direct search"); return; }
            int exhaustiveCheaper = 0, onRoute = 0, turned = 0, sameLane = 0, notCar = 0, examples = 0;
            foreach (var t in under)
            {
                double sum = t.To[t.BestVia].x + t.From[t.BestVia].x;
                bool cheaper = !float.IsNaN(t.Exhaustive.m_TotalCost) && t.Exhaustive.m_TotalCost <= sum * 1.02;
                if (cheaper) exhaustiveCheaper++;
                bool passes = t.Streets.Contains(vias[t.BestVia]);
                if (passes) onRoute++;
                float turn = math.dot(t.ArriveHeading, t.LeaveHeading);
                bool uTurn = math.lengthsq(t.ArriveHeading) > 0 && math.lengthsq(t.LeaveHeading) > 0 && turn < -0.5f;
                if (uTurn) turned++;
                if (t.ArriveLane != Entity.Null && t.ArriveLane == t.LeaveLane) sameLane++;
                bool car = (t.FirstLegMethods & (PathMethod.Road | PathMethod.MediumRoad)) != 0 && (t.SecondLegMethods & (PathMethod.Road | PathMethod.MediumRoad)) != 0;
                if (!car) notCar++;
                if (examples++ < 12)
                    Mod.Log.Info($"via-survey check: {t.Distance:F0} m; direct cost {t.Direct.m_TotalCost:F0} time {t.Direct.m_Duration:F0} by {t.Direct.m_Methods}; " +
                                 $"exhaustive cost {t.Exhaustive.m_TotalCost:F0} time {t.Exhaustive.m_Duration:F0}; via {t.BestVia} cost {t.To[t.BestVia].x:F0}+{t.From[t.BestVia].x:F0}={sum:F0} " +
                                 $"time {t.To[t.BestVia].y + t.From[t.BestVia].y:F0} by {t.FirstLegMethods} then {t.SecondLegMethods}; on the direct route {passes}; " +
                                 $"heading at the via {turn:F2}{(uTurn ? " (turned back)" : "")}{(t.ArriveLane == t.LeaveLane ? ", same lane" : "")}");
            }
            Mod.Log.Info($"via-survey checks of {under.Count} trips with the via cost more than 2% under the direct search: the exhaustive search as cheap as the via (within 2%) for {exhaustiveCheaper}; " +
                         $"the via on the direct route for {onRoute}; the car turned back at the via for {turned} (same lane both ways {sameLane}); a leg not by car for {notCar}");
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
            ChooseLandmarks();
            foreach (var t in testing)
            {
                t.To = Enumerable.Repeat(new float2(float.NaN, float.NaN), tried).ToArray();
                t.From = (float2[])t.To.Clone();
                t.ViaToHome = Enumerable.Repeat(double.NaN, tried).ToArray();
                t.WorkToVia = (double[])t.ViaToHome.Clone();
                t.LandmarkToHome = Enumerable.Repeat(double.NaN, landmarks.Count).ToArray();
                t.HomeToLandmark = (double[])t.LandmarkToHome.Clone();
                t.LandmarkToWork = (double[])t.LandmarkToHome.Clone();
                t.WorkToLandmark = (double[])t.LandmarkToHome.Clone();
                // A trip's direct search and its legs together, on the same traffic.
                inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Direct });
                for (int v = 0; v < tried; v++)
                {
                    inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Via, Index = v, Leg = 0 });
                    inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Via, Index = v, Leg = 1 });
                    inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Via, Index = v, Leg = 2 });
                    inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Via, Index = v, Leg = 3 });
                }
                for (int l = 0; l < landmarks.Count; l++)
                    for (int leg = 0; leg < 4; leg++)
                        inLine.Enqueue(new Ask { Trip = t, Kind = Kind.Landmark, Index = l, Leg = leg });
            }
            // Some homes' trips to other test trips' workplaces, for the pruning count.
            for (int h = 0; h < Math.Min(Homes, testing.Count); h++)
                foreach (int j in CandidatesFor(h))
                    if (j != h) inLine.Enqueue(new Ask { Trip = testing[h], Kind = Kind.Pair, Index = j });
            stage = Stage.Legs;
        }

        // The street farthest from the middle of the test homes in each of eight
        // directions: landmarks bound best from the edge of the city.
        private void ChooseLandmarks()
        {
            var em = EntityManager;
            landmarks.Clear();
            if (testing.Count == 0 || roads.IsEmptyIgnoreFilter) return;
            var middle = float2.zero;
            foreach (var t in testing) middle += em.GetComponentData<Transform>(t.Home).m_Position.xz;
            middle /= testing.Count;
            var far = new Entity[Landmarks];
            var reach = new float[Landmarks];
            using var all = roads.ToEntityArray(Allocator.Temp);
            foreach (var road in all)
            {
                var curve = em.GetComponentData<Game.Net.Curve>(road).m_Bezier;
                var at = (curve.a.xz + curve.d.xz) * 0.5f - middle;
                float d = math.length(at);
                int sector = (int)math.floor((math.atan2(at.y, at.x) + math.PI) / (2 * math.PI) * Landmarks) % Landmarks;
                if (d > reach[sector]) { reach[sector] = d; far[sector] = road; }
            }
            landmarks.AddRange(far.Where(e => e != Entity.Null));
        }

        // For a test home: the workplaces of the test trips nearest it and others spread
        // over the rest, its own among them. The same list each time it is asked for.
        private List<int> CandidatesFor(int h)
        {
            var em = EntityManager;
            var home = em.GetComponentData<Transform>(testing[h].Home).m_Position.xz;
            var byDistance = Enumerable.Range(0, testing.Count)
                .OrderBy(j => math.distance(home, em.GetComponentData<Transform>(testing[j].Work).m_Position.xz)).ToList();
            var list = byDistance.Take(Candidates / 2).ToList();
            var rest = byDistance.Skip(Candidates / 2).ToList();
            for (int k = 0; k < rest.Count && list.Count < Candidates; k += Math.Max(1, rest.Count / (Candidates - Candidates / 2))) list.Add(rest[k]);
            if (!list.Contains(h)) list[list.Count - 1] = h;
            return list;
        }

        private double Upper(Trip a, Trip b, int vias)
        {
            double best = double.PositiveInfinity;
            for (int v = 0; v < Math.Min(vias, Math.Min(a.To.Length, b.From.Length)); v++)
            {
                double c = a.To[v].x + b.From[v].x;
                if (c < best) best = c;
            }
            return best;
        }

        private enum Marks { Edge, Vias, Both }

        private double Lower(Trip a, Trip b, Marks marks = Marks.Edge)
        {
            double edge = marks == Marks.Vias ? 0 : ViaChoice.LowerBound(a.LandmarkToHome, b.LandmarkToWork, a.HomeToLandmark, b.WorkToLandmark);
            if (marks == Marks.Edge) return edge;
            int n = Math.Min(a.To.Length, b.From.Length);
            var viaToWork = b.From.Take(n).Select(f => (double)f.x).ToList();
            var homeToVia = a.To.Take(n).Select(f => (double)f.x).ToList();
            double via = ViaChoice.LowerBound(a.ViaToHome.Take(n).ToList(), viaToWork, homeToVia, b.WorkToVia.Take(n).ToList());
            return Math.Max(edge, via);
        }

        private void ReportBounds()
        {
            var drove = testing.Where(t => t.Drove && t.Direct.m_TotalCost > 0).ToList();
            foreach (var (marksName, marks) in new[] { ($"{landmarks.Count} landmarks at the city's edge", Marks.Edge), ($"{Math.Min(TriedVias, vias.Count)} via points as landmarks", Marks.Vias), ("both", Marks.Both) })
            {
            var ratio = drove.Select(t => Lower(t, t, marks) / t.Direct.m_TotalCost).ToList();
            if (ratio.Count > 0)
                Mod.Log.Info($"via-survey: {marksName}; lower bound / direct cost over {ratio.Count} trips: " +
                             $"10th {ViaChoice.Percentile(ratio, 0.1):F2}, median {ViaChoice.Percentile(ratio, 0.5):F2}, 90th {ViaChoice.Percentile(ratio, 0.9):F2}; " +
                             $"at least 0.8 {ratio.Count(r => r >= 0.8) / (double)ratio.Count:P0}, at least 0.5 {ratio.Count(r => r >= 0.5) / (double)ratio.Count:P0}; " +
                             $"above the direct cost by more than 2% (the bound failing) {ratio.Count(r => r > 1.02) / (double)ratio.Count:P0}");
            }
            var under = drove.Select(t => Upper(t, t, TriedVias) / t.Direct.m_TotalCost).Where(r => !double.IsInfinity(r)).ToList();
            if (under.Count > 0)
                Mod.Log.Info($"via-survey: cost by {Math.Min(TriedVias, vias.Count)} via points below the direct cost by more than 2% (the direct search not the cheapest) {under.Count(r => r < 0.98) / (double)under.Count:P0} of {under.Count} trips");

            // The pruning count: for each home, the least cost among its candidates.
            double typical = ViaChoice.Percentile(drove.Select(t => (double)t.Direct.m_TotalCost), 0.5);
            foreach (var (name, pay) in new[] { ("commute only", false), ("with pay differences up to a typical commute", true) })
                foreach (var (rule, tolerance, nearest, marks) in new[] { ("exact, edge landmarks", 0.0, false, Marks.Edge), ("exact, both kinds of landmark", 0.0, false, Marks.Both),
                                                                           ("within 5%, both kinds of landmark", 0.05, false, Marks.Both), ("exact, edge landmarks, 5 nearest always searched", 0.0, true, Marks.Edge) })
                {
                    var searched = new List<double>();
                    int right = 0, homes = 0, possible = 0;
                    for (int h = 0; h < Math.Min(Homes, testing.Count); h++)
                    {
                        var a = testing[h];
                        if (!a.Drove) continue;
                        var list = CandidatesFor(h);
                        var exact = new List<double>();
                        var low = new List<double>();
                        var high = new List<double>();
                        foreach (int j in list)
                        {
                            double e = j == h ? a.Direct.m_TotalCost : a.ToWorkOf.TryGetValue(j, out var c) ? c : double.NaN;
                            if (double.IsNaN(e) || e <= 0) continue;
                            // A made-up difference in pay, the same for a workplace each time.
                            double offset = pay ? typical * ((uint)testing[j].Work.GetHashCode() * 2654435761u % 1000) / 1000.0 : 0;
                            exact.Add(e + offset);
                            // Not clipped at the exact figure: a failing bound must show as a wrong answer.
                            low.Add(Lower(a, testing[j], marks) + offset);
                            high.Add(Upper(a, testing[j], TriedVias) + offset);
                        }
                        if (exact.Count < 2) continue;
                        homes++;
                        possible += exact.Count;
                        var first = nearest ? Enumerable.Range(0, Math.Min(NearestAlways, exact.Count)).ToList() : null;
                        var (n, found) = ViaChoice.Prune(low, high, exact, tolerance, first);
                        searched.Add(n);
                        if (found >= 0 && exact[found] <= exact.Min() * (1 + tolerance) + 1e-6) right++;
                    }
                    if (homes == 0) continue;
                    Mod.Log.Info($"via-survey: pruning, {name}, {rule}: of {possible / (double)homes:F0} workplaces a home, searched median {ViaChoice.Percentile(searched, 0.5):F0}, " +
                                 $"90th {ViaChoice.Percentile(searched, 0.9):F0}, most {searched.Max():F0}; best found for {right} of {homes} homes");
                }
        }

        private void Report(uint frame)
        {
            var drove = testing.Where(t => t.Drove).ToList();
            var routes = drove.Select(t => (ICollection<Entity>)t.Streets).ToList();
            Mod.Log.Info($"via-survey: {training.Count} routes to choose from, {drove.Count} of {testing.Count} test trips driven; {asked} searches ({gaveUp} given up) in {unchecked(frame - started)} frames");
            ReportBounds();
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
            waiting.Clear(); spare.Clear(); inLine.Clear(); training.Clear(); testing.Clear(); vias.Clear(); landmarks.Clear();
        }
    }
}
