using System;
using System.Collections.Generic;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Shared read-only service: the move-in projection. Recent home seekers take, in
    // turn, the best-scoring home they can afford among homes free now, homes under
    // construction (as if finished), and a proposal, as the game has them choose.
    // What a home is worth to a household is the game's home score plus the game's
    // wellbeing for what its income leaves after rent and the home's bills; from
    // that it answers "at what rent would this fill?". It never writes to the game.
    public partial class HousingProjection : GameSystemBase
    {
        public sealed class View
        {
            public readonly List<SeekerRecorder.Seeker> Households = new List<SeekerRecorder.Seeker>();
            public readonly List<HomeSeeker> Seekers = new List<HomeSeeker>();
            public readonly List<HomeOption> Options = new List<HomeOption>();
            // The building each option is in, in the same order.
            public readonly List<Entity> Buildings = new List<Entity>();
            public readonly List<HomeScoreAdapter.OptionQuality> Qualities = new List<HomeScoreAdapter.OptionQuality>();
            public int FreeNow, UnderConstruction;
            public EconomyParameterData Economy;
            public double MaxRent;
            public HomeValuation Valuation = new HomeValuation();
            // The average resident's home: the game's score of it and what it costs a day.
            public HomeDeal? Typical;
            // The residents looked at, on average: how happy they are and what their
            // homes are worth to them. It tells how happy a household with no home
            // yet would be in a home worth a given amount.
            public ResidentAnchor? ResidentsOnAverage;
            public int Residents;
            // The scores of the residents' homes looked at, lowest first.
            public readonly List<double> ResidentScores = new List<double>();
            // For the log: the middle happiness of the seekers that can bid, and how many
            // of them are held to the world outside rather than to another home here.
            public double MiddleHappiness;
            public int HeldByOutside, CanBid;
            // How many recorded seekers each one looked at stands for. Above one in a
            // city with more seekers than can be looked at; free homes are then counted
            // in the same proportion, so that homes per seeker stay as they are.
            public double Weight = 1;
            public HomeOutcome[]? Outcomes;
            public double?[]? References;
            // Scores of the standing options, per household, computed once; the last
            // column is recomputed for whichever proposal is being judged.
            private double[][]? matrix;
            private int proposalColumn = -1;

            private double Compute(int h, int o)
            {
                var s = Households[h];
                return HomeScoreAdapter.Score(Qualities[o], s.Size, s.Children, s.Happiness);
            }

            public void EnsureMatrix()
            {
                if (matrix != null) return;
                matrix = new double[Households.Count][];
                for (int i = 0; i < matrix.Length; i++)
                {
                    matrix[i] = new double[Options.Count + 1];
                    for (int j = 0; j < Options.Count; j++) matrix[i][j] = Compute(i, j);
                }
                proposalColumn = Options.Count;
            }

            public double Score(int h, int o)
            {
                EnsureMatrix();
                return o < proposalColumn ? matrix![h][o] : Compute(h, o);
            }

            // Scores for a proposal appended as the last option.
            public void PrepareProposal()
            {
                if (matrix == null || Options.Count - 1 != proposalColumn) return;
                for (int i = 0; i < matrix.Length; i++) matrix[i][proposalColumn] = Compute(i, proposalColumn);
            }

            // A home added to the options after the view was read. The scores already
            // worked out are kept and one column is added for it.
            public void AddStanding(HomeOption option, Entity building, HomeScoreAdapter.OptionQuality quality)
            {
                Options.Add(option); Buildings.Add(building); Qualities.Add(quality);
                Outcomes = null; References = null;
                if (matrix == null) return;
                int at = Options.Count - 1;
                for (int i = 0; i < matrix.Length; i++)
                {
                    var row = new double[Options.Count + 1];
                    Array.Copy(matrix[i], row, at);
                    row[at] = Compute(i, at);
                    matrix[i] = row;
                }
                proposalColumn = Options.Count;
            }

            public double ScoreWithProposal(int h, int o) =>
                matrix != null && o <= proposalColumn && o < matrix[h].Length ? matrix[h][o] : Compute(h, o);
        }

        private const int MaxSeekers = 300, MaxOptions = 600;
        // Residents looked at for the typical home.
        private const int MaxResidents = 2000;
        private EntityQuery homes, homesFree, homesBuilding, residents;
        // The homes on each street, for lending a proposal its neighbour's figures.
        private Dictionary<Entity, List<(Entity building, float curve)>>? onStreet;
        private uint onStreetFrame;
        // The frame the game's score inputs were last fetched in. A view is kept over
        // many frames; the inputs are fetched again in each frame it is used.
        private uint inputsFrame = uint.MaxValue;
        private bool inputsReady;
        private SimulationSystem simulation = null!;
        private HomeScoreAdapter adapter = null!;
        private HouseholdCosts costs = null!;
        private SeekerRecorder recorder = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            adapter = World.GetOrCreateSystemManaged<HomeScoreAdapter>();
            costs = World.GetOrCreateSystemManaged<HouseholdCosts>();
            recorder = World.GetOrCreateSystemManaged<SeekerRecorder>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            residents = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<PropertyRenter>(), ComponentType.ReadOnly<HouseholdCitizen>() },
                None = new[]
                {
                    ComponentType.ReadOnly<TouristHousehold>(), ComponentType.ReadOnly<CommuterHousehold>(), ComponentType.ReadOnly<HomelessHousehold>(),
                    ComponentType.ReadOnly<MovingAway>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                },
            });
            homes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<ResidentialProperty>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>() },
            });
            // Only buildings with a home on the market or still being built are read
            // for the options: a city has few of those among all its homes.
            EntityQueryDesc Homes(ComponentType state) => new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<ResidentialProperty>(), state },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>() },
            };
            homesFree = GetEntityQuery(Homes(ComponentType.ReadOnly<PropertyOnMarket>()));
            homesBuilding = GetEntityQuery(Homes(ComponentType.ReadOnly<UnderConstruction>()));
            Enabled = false;
        }

        protected override void OnUpdate() { }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            onStreet = null;
            inputsFrame = uint.MaxValue;
        }

        // Fetches the game's score inputs, once a frame. Call after completing jobs.
        private bool Inputs()
        {
            uint frame = simulation.frameIndex;
            if (frame != inputsFrame) { inputsReady = adapter.Begin(); inputsFrame = frame; }
            return inputsReady;
        }

        private struct Candidate
        {
            public Entity Building, Prefab;
            public Building Data;
            public int Free;
            public double Rent;
            public bool BeingBuilt;
            // Between 0 and 1, the same for a building at every look and after a load.
            public double Draw;
        }

        // A number between 0 and 1 that depends only on where something stands.
        private static double DrawAt(float x, float z)
        {
            double v = Math.Sin(x * 12.9898 + z * 78.233) * 43758.5453;
            return v - Math.Floor(v);
        }

        // Free homes in a building when each seeker looked at stands for several: the
        // same share of them, rounded up or down by the building's own draw so that
        // the city's total comes out right and a building's count does not flicker.
        private static int Share(int free, double weight, double draw) =>
            weight <= 1 ? free : (int)Math.Floor(free / weight + draw);

        // What a home is worth to a household, as home choice and the land value check
        // both weigh it: the game's wellbeing for what is left after the home and the
        // commute, with the tie-break job choice uses where the curve is flat. Call after
        // the game's score inputs are fetched (Build, Prepare or Ready).
        public HomeValuation Valuation()
        {
            var valuation = new HomeValuation { Wellbeing = adapter.ConsumptionWellbeing, TieBreak = JobChoice.SpareTieBreak };
            // What the world outside is taken to offer: the happiness at which the game's
            // demand for homes counts the city as neither drawing people nor putting them off.
            var demand = GetEntityQuery(ComponentType.ReadOnly<DemandParameterData>());
            if (!demand.IsEmptyIgnoreFilter) valuation.OutsideHappiness = demand.GetSingleton<DemandParameterData>().m_NeutralHappiness;
            return valuation;
        }

        // Fetches the game's score inputs for this frame; false if they are not ready.
        public bool Ready() => Inputs();

        // Builds the market as it stands. Call after completing jobs. Null if the game's
        // score inputs are not ready. sampleOffset, from 0 to 1, picks which recorded
        // seekers are looked at where there are more than can be; residentsFrom lends
        // the residents' figures of a view read just before, instead of reading them again.
        public View? Build(EconomyParameterData economy, double sampleOffset = 0, View? residentsFrom = null)
        {
            if (!Inputs()) return null;
            var em = EntityManager;
            costs.Refresh(simulation.frameIndex);
            var view = new View { Economy = economy, Valuation = Valuation() };
            var bills = new Dictionary<Entity, double>();
            double BillsAt(Entity home)
            {
                if (!bills.TryGetValue(home, out double b))
                    bills[home] = b = costs.HomeBills(home, em.GetComponentData<PrefabRef>(home).m_Prefab, economy);
                return b;
            }
            var candidates = new List<Candidate>();
            for (int pass = 0; pass < 2; pass++)
            using (var entities = (pass == 0 ? homesBuilding : homesFree).ToEntityArray(Allocator.Temp))
                foreach (var building in entities)
                {
                    var prefab = em.GetComponentData<PrefabRef>(building).m_Prefab;
                    bool building_ = em.HasComponent<UnderConstruction>(building);
                    // A building being rebuilt while on the market was read in the first pass.
                    if (building_ && pass == 1) continue;
                    if (building_)
                    {
                        var next = em.GetComponentData<UnderConstruction>(building).m_NewPrefab;
                        if (next != Entity.Null) prefab = next;
                    }
                    if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                    int units = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential);
                    if (units <= 0) continue;
                    var data = em.GetComponentData<Building>(building);
                    // Homes not taken: a building going up has none taken, one being
                    // rebuilt to a higher level keeps its households.
                    int households = 0;
                    if (em.HasBuffer<Renter>(building))
                        foreach (var r in em.GetBuffer<Renter>(building, true))
                            if (em.HasComponent<Household>(r.m_Renter)) households++;
                    int free = units - households;
                    if (free <= 0) continue;
                    double rent = building_ ? GameReads.RentPerUnit(em, prefab, GameReads.LandValueOf(em, data.m_RoadEdge), economy)
                                            : em.GetComponentData<PropertyOnMarket>(building).m_AskingRent;
                    var at = em.HasComponent<Game.Objects.Transform>(building) ? em.GetComponentData<Game.Objects.Transform>(building).m_Position : default;
                    candidates.Add(new Candidate { Building = building, Prefab = prefab, Data = data, Free = free, Rent = rent, BeingBuilt = building_, Draw = DrawAt(at.x, at.z) });
                    if (building_) view.UnderConstruction += free; else view.FreeNow += free;
                }
            // Each seeker looked at stands for this many of those recorded. If the free
            // homes in that proportion are still more buildings than can be looked at,
            // fewer seekers are looked at, each standing for more.
            var sample = recorder.Recent(MaxSeekers, sampleOffset);
            double weight = sample.Count > 0 ? Math.Max(1.0, recorder.Count / (double)sample.Count) : 1;
            for (int round = 0; round < 6; round++)
            {
                int kept = 0;
                foreach (var c in candidates) if (Share(c.Free, weight, c.Draw) > 0) kept++;
                if (kept <= MaxOptions) break;
                weight *= 1.05 * kept / MaxOptions;
            }
            int looked = sample.Count == 0 ? 0 : Math.Max(1, Math.Min(sample.Count, (int)Math.Round(recorder.Count / weight)));
            if (looked < sample.Count)
            {
                var fewer = new List<SeekerRecorder.Seeker>(looked);
                double step = sample.Count / (double)looked;
                for (int i = 0; i < looked; i++) fewer.Add(sample[(int)(i * step)]);
                sample = fewer;
            }
            if (sample.Count > 0) weight = Math.Max(1.0, recorder.Count / (double)sample.Count);
            view.Weight = weight;
            foreach (var c in candidates)
            {
                if (view.Options.Count >= MaxOptions) break;
                int share = Share(c.Free, weight, c.Draw);
                if (share <= 0) continue;
                view.Options.Add(new HomeOption { Units = share, Rent = c.Rent, Bills = c.BeingBuilt ? costs.HomeBills(Entity.Null, c.Prefab, economy) : BillsAt(c.Building) });
                view.Buildings.Add(c.Building);
                view.Qualities.Add(adapter.Quality(c.Building, c.Prefab, c.Data));
            }
            foreach (var s in sample)
            {
                double current = double.NegativeInfinity, cost = 0;
                // A household recorded while it had no home may have found one since.
                var home = s.CurrentHome; int rentNow = s.CurrentRent;
                if (em.Exists(s.Household) && em.HasComponent<PropertyRenter>(s.Household))
                {
                    var live = em.GetComponentData<PropertyRenter>(s.Household);
                    home = live.m_Property; rentNow = live.m_Rent;
                }
                if (home != Entity.Null && em.Exists(home) && em.HasComponent<Building>(home) && em.HasComponent<PrefabRef>(home))
                {
                    var q = adapter.Quality(home, em.GetComponentData<PrefabRef>(home).m_Prefab, em.GetComponentData<Building>(home));
                    current = HomeScoreAdapter.Score(q, s.Size, s.Children, s.Happiness);
                    cost = rentNow + BillsAt(home);
                }
                view.Households.Add(s);
                view.Seekers.Add(new HomeSeeker { Income = s.Income, Size = s.Size, NeedsSupport = s.NeedsSupport, CurrentScore = current, CurrentCost = cost, Happiness = s.Happiness });
                view.MaxRent = Math.Max(view.MaxRent, s.Income);
            }
            var happiness = new List<double>();
            foreach (var seeker in view.Seekers)
                if (!seeker.NeedsSupport) happiness.Add(seeker.Happiness ?? 0);
            happiness.Sort();
            view.MiddleHappiness = happiness.Count > 0 ? happiness[happiness.Count / 2] : 0;
            // The residents' homes: the typical one for the log, and how happy residents
            // are with what their homes are worth to them.
            if (residentsFrom != null)
            {
                view.Residents = residentsFrom.Residents;
                view.ResidentScores.AddRange(residentsFrom.ResidentScores);
                view.Typical = residentsFrom.Typical;
                view.ResidentsOnAverage = residentsFrom.ResidentsOnAverage;
                return view;
            }
            using (var housed = residents.ToEntityArray(Allocator.Temp))
            {
                var qualities = new Dictionary<Entity, HomeScoreAdapter.OptionQuality>();
                double scoreSum = 0, costSum = 0, happySum = 0, worthSum = 0; int n = 0;
                double share = Mod.Settings?.CommuteValueShare ?? 0.5;
                int stride = Math.Max(1, housed.Length / MaxResidents);
                for (int i = 0; i < housed.Length; i += stride)
                {
                    var renting = em.GetComponentData<PropertyRenter>(housed[i]);
                    var home = renting.m_Property;
                    if (home == Entity.Null || !em.HasComponent<ResidentialProperty>(home) || !em.HasComponent<Building>(home) || !em.HasComponent<PrefabRef>(home)) continue;
                    var members = em.GetBuffer<HouseholdCitizen>(housed[i], true);
                    if (members.Length == 0) continue;
                    int children = 0, happy = 0;
                    // Their commute as the game last timed it, valued as home choice values it.
                    double commute = 0;
                    for (int m = 0; m < members.Length; m++)
                    {
                        var member = members[m].m_Citizen;
                        if (!em.HasComponent<Citizen>(member)) continue;
                        var c = em.GetComponentData<Citizen>(member);
                        happy += c.Happiness;
                        if (c.GetAge() == CitizenAge.Child) children++;
                        if (em.HasComponent<Worker>(member))
                        {
                            var worker = em.GetComponentData<Worker>(member);
                            bool cityService = worker.m_Workplace != Entity.Null && em.Exists(worker.m_Workplace) && !em.HasComponent<Game.Companies.CompanyData>(worker.m_Workplace);
                            commute += HomeCommute.Trip(worker.m_LastCommuteTime, CommuteTable.HourlyPay(worker.m_Level, cityService, economy), share);
                        }
                    }
                    if (!qualities.TryGetValue(home, out var q))
                        qualities[home] = q = adapter.Quality(home, em.GetComponentData<PrefabRef>(home).m_Prefab, em.GetComponentData<Building>(home));
                    double score = HomeScoreAdapter.Score(q, members.Length, children, happy / members.Length);
                    scoreSum += score; view.ResidentScores.Add(score);
                    double cost = renting.m_Rent + BillsAt(home);
                    costSum += cost;
                    happySum += happy / (double)members.Length;
                    worthSum += view.Valuation.Total(new HomeSeeker { Income = em.GetComponentData<Household>(housed[i]).m_Income, Size = members.Length }, score, cost, commute);
                    n++;
                }
                view.Residents = n;
                view.ResidentScores.Sort();
                if (n > 0)
                {
                    view.Typical = new HomeDeal { Score = scoreSum / n, Cost = costSum / n };
                    view.ResidentsOnAverage = new ResidentAnchor { Happiness = happySum / n, Worth = worthSum / n };
                }
            }
            return view;
        }

        // A neighbour on the same street to borrow per-building factors from.
        // The finished home nearest along the street, so the answer does not depend on
        // the order the game happens to list buildings in. The list of homes by street
        // is read again every 1024 frames.
        public Entity Neighbour(Entity edge, float curvePosition)
        {
            if (edge == Entity.Null) return Entity.Null;
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            if (onStreet == null || unchecked(frame - onStreetFrame) >= 1024)
            {
                onStreet = new Dictionary<Entity, List<(Entity, float)>>();
                onStreetFrame = frame;
                using var entities = homes.ToEntityArray(Allocator.Temp);
                using var datas = homes.ToComponentDataArray<Building>(Allocator.Temp);
                for (int i = 0; i < entities.Length; i++)
                {
                    if (datas[i].m_RoadEdge == Entity.Null) continue;
                    if (!onStreet.TryGetValue(datas[i].m_RoadEdge, out var list)) onStreet[datas[i].m_RoadEdge] = list = new List<(Entity, float)>();
                    list.Add((entities[i], datas[i].m_CurvePosition));
                }
            }
            if (!onStreet.TryGetValue(edge, out var there)) return Entity.Null;
            Entity best = Entity.Null;
            float nearest = float.MaxValue;
            foreach (var (building, curve) in there)
            {
                float d = Math.Abs(curve - curvePosition);
                if (d >= nearest || !em.Exists(building) || em.HasComponent<UnderConstruction>(building) || em.HasComponent<Deleted>(building)) continue;
                nearest = d; best = building;
            }
            return best;
        }

        // The highest rent per home at which a proposed building would fill.
        public double? ProposalFillPrice(View view, Entity prefab, Building location, double maxRent)
        {
            if (!EntityManager.HasComponent<BuildingPropertyData>(prefab)) return null;
            int units = EntityManager.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential);
            if (units <= 0 || view.Seekers.Count == 0 || !Inputs()) return null;
            var quality = adapter.Quality(Neighbour(location.m_RoadEdge, location.m_CurvePosition), prefab, location);
            view.EnsureMatrix(); // fix the standing options' scores before the proposal is added
            // Where each seeker looked at stands for several, the building fills when
            // its homes in that proportion are taken, and at least one.
            int needed = view.Weight <= 1 ? units : Math.Max(1, (int)Math.Ceiling(units / view.Weight));
            view.Options.Add(new HomeOption { Units = needed, Rent = 0, Bills = costs.HomeBills(Entity.Null, prefab, view.Economy) });
            view.Qualities.Add(quality);
            try
            {
                view.PrepareProposal();
                return HomeMarket.FillPrice(view.Seekers, view.Options, view.Options.Count - 1, view.ScoreWithProposal, view.Valuation, view.ResidentsOnAverage,
                    Math.Max(maxRent, view.MaxRent));
            }
            finally
            {
                view.Options.RemoveAt(view.Options.Count - 1);
                view.Qualities.RemoveAt(view.Qualities.Count - 1);
            }
        }

        // A building just let through, added to a view already read, so that the next
        // proposal counts its homes as competition without the whole market being read
        // again. Its homes count in the same proportion as every other building's, at
        // the rent the game would set there.
        public void AddApproved(View view, Entity prefab, Building location, float x, float z)
        {
            var em = EntityManager;
            if (!em.HasComponent<BuildingPropertyData>(prefab)) return;
            int units = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential);
            if (units <= 0 || !Inputs()) return;
            view.UnderConstruction += units;
            int share = Share(units, view.Weight, DrawAt(x, z));
            if (share <= 0 || view.Options.Count >= MaxOptions) return;
            view.AddStanding(
                new HomeOption
                {
                    Units = share, Bills = costs.HomeBills(Entity.Null, prefab, view.Economy),
                    Rent = GameReads.RentPerUnit(em, prefab, GameReads.LandValueOf(em, location.m_RoadEdge), view.Economy),
                },
                Entity.Null, adapter.Quality(Neighbour(location.m_RoadEdge, location.m_CurvePosition), prefab, location));
        }

        // The homes on a full street as something to bid for: the street, a building
        // that stands for its homes, and the rent a home like that has there now.
        public struct StreetTarget
        {
            public Entity Street, Like;
            public double Rent;
        }

        // Full streets made ready to bid for: a home like those there, what it costs
        // besides rent, and its quality, worked out once for several views.
        public sealed class PreparedStreets
        {
            public readonly List<StreetTarget> Streets = new List<StreetTarget>();
            public readonly List<HomeTarget> Targets = new List<HomeTarget>();
            public readonly List<HomeScoreAdapter.OptionQuality> Qualities = new List<HomeScoreAdapter.OptionQuality>();
        }

        // Null if the game's score inputs are not ready. Call after completing jobs.
        public PreparedStreets? Prepare(IReadOnlyList<StreetTarget> streets, EconomyParameterData economy)
        {
            if (!Inputs()) return null;
            var em = EntityManager;
            var prepared = new PreparedStreets();
            foreach (var s in streets)
            {
                if (!em.Exists(s.Like) || !em.HasComponent<PrefabRef>(s.Like) || !em.HasComponent<Building>(s.Like)) continue;
                var prefab = em.GetComponentData<PrefabRef>(s.Like).m_Prefab;
                prepared.Streets.Add(s);
                prepared.Targets.Add(new HomeTarget { Rent = s.Rent, Bills = costs.HomeBills(s.Like, prefab, economy) });
                prepared.Qualities.Add(adapter.Quality(s.Like, prefab, em.GetComponentData<Building>(s.Like)));
            }
            return prepared;
        }

        // Bids for homes on full streets from the seekers of one view. Each bids for every
        // street whose home it would rather have at the rent there now than what it gets
        // otherwise; its bid is the most it would pay there. Each bid goes into that
        // street's book as a multiple of the rent there now, standing for as many
        // households as the seeker does, times share. Returns how many bids were made.
        public int StreetBids(View view, PreparedStreets prepared, Dictionary<Entity, MarketLandValue.WeightedBids> into, double share)
        {
            if (view.Seekers.Count == 0 || prepared.Streets.Count == 0) return 0;
            view.Outcomes ??= HomeMarket.Settle(view.Seekers, view.Options, view.Score);
            if (view.References == null)
            {
                view.References = HomeMarket.References(view.Seekers, view.Outcomes, view.Valuation, view.ResidentsOnAverage);
                for (int h = 0; h < view.Seekers.Count; h++)
                {
                    if (view.Seekers[h].NeedsSupport) continue;
                    view.CanBid++;
                    var outside = view.Valuation.LeaveWorth(view.Seekers[h], view.ResidentsOnAverage);
                    if (outside.HasValue && view.References[h].HasValue && outside.Value >= view.References[h]!.Value) view.HeldByOutside++;
                }
            }
            var bids = HomeMarket.Bids(view.Seekers, view.Outcomes, view.References, prepared.Targets,
                (h, t) => HomeScoreAdapter.Score(prepared.Qualities[t], view.Households[h].Size, view.Households[h].Children, view.Households[h].Happiness),
                view.Valuation, Math.Max(1, view.MaxRent));
            int made = 0;
            for (int t = 0; t < prepared.Streets.Count; t++)
            {
                if (bids[t].Count == 0) continue;
                double rent = Math.Max(1, prepared.Streets[t].Rent);
                var street = prepared.Streets[t].Street;
                if (!into.TryGetValue(street, out var book)) into[street] = book = new MarketLandValue.WeightedBids();
                foreach (double bid in bids[t]) book.Add(bid / rent, view.Weight * share);
                made += bids[t].Count;
            }
            return made;
        }
    }
}
