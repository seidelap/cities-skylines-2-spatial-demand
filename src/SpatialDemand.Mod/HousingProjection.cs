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
            public int Residents;
            // The scores of the residents' homes looked at, lowest first.
            public readonly List<double> ResidentScores = new List<double>();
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

            public double ScoreWithProposal(int h, int o) =>
                matrix != null && o <= proposalColumn && o < matrix[h].Length ? matrix[h][o] : Compute(h, o);
        }

        private const int MaxSeekers = 300, MaxOptions = 400;
        // Residents looked at for the typical home.
        private const int MaxResidents = 200;
        private EntityQuery homes, residents;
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
            Enabled = false;
        }

        protected override void OnUpdate() { }

        // Builds the market as it stands. Call after completing jobs. Null if the game's
        // score inputs are not ready.
        public View? Build(EconomyParameterData economy)
        {
            if (!adapter.Begin()) return null;
            var em = EntityManager;
            costs.Refresh(simulation.frameIndex);
            var view = new View { Economy = economy };
            view.Valuation = new HomeValuation { Wellbeing = adapter.ConsumptionWellbeing };
            var bills = new Dictionary<Entity, double>();
            double BillsAt(Entity home)
            {
                if (!bills.TryGetValue(home, out double b))
                    bills[home] = b = costs.HomeBills(home, em.GetComponentData<PrefabRef>(home).m_Prefab, economy);
                return b;
            }
            using var entities = homes.ToEntityArray(Allocator.Temp);
            foreach (var building in entities)
            {
                if (view.Options.Count >= MaxOptions) break;
                var prefab = em.GetComponentData<PrefabRef>(building).m_Prefab;
                bool building_ = em.HasComponent<UnderConstruction>(building);
                if (building_)
                {
                    var next = em.GetComponentData<UnderConstruction>(building).m_NewPrefab;
                    if (next != Entity.Null) prefab = next;
                }
                if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                int units = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential);
                if (units <= 0) continue;
                var data = em.GetComponentData<Building>(building);
                double rent;
                int free;
                if (building_)
                {
                    free = units;
                    rent = GameReads.RentPerUnit(em, prefab, GameReads.LandValueOf(em, data.m_RoadEdge), economy);
                }
                else
                {
                    if (!em.HasComponent<PropertyOnMarket>(building)) continue;
                    int households = 0;
                    if (em.HasBuffer<Renter>(building))
                        foreach (var r in em.GetBuffer<Renter>(building, true))
                            if (em.HasComponent<Household>(r.m_Renter)) households++;
                    free = units - households;
                    rent = em.GetComponentData<PropertyOnMarket>(building).m_AskingRent;
                }
                if (free <= 0) continue;
                view.Options.Add(new HomeOption { Units = free, Rent = rent, Bills = building_ ? costs.HomeBills(Entity.Null, prefab, economy) : BillsAt(building) });
                view.Buildings.Add(building);
                view.Qualities.Add(adapter.Quality(building, prefab, data));
                if (building_) view.UnderConstruction += free; else view.FreeNow += free;
            }
            foreach (var s in recorder.Recent(MaxSeekers))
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
                view.Seekers.Add(new HomeSeeker { Income = s.Income, Size = s.Size, NeedsSupport = s.NeedsSupport, CurrentScore = current, CurrentCost = cost });
                view.MaxRent = Math.Max(view.MaxRent, s.Income);
            }
            // The typical resident's home, for households that have none to compare with.
            using (var housed = residents.ToEntityArray(Allocator.Temp))
            {
                var qualities = new Dictionary<Entity, HomeScoreAdapter.OptionQuality>();
                double scoreSum = 0, costSum = 0; int n = 0;
                int stride = Math.Max(1, housed.Length / MaxResidents);
                for (int i = 0; i < housed.Length; i += stride)
                {
                    var renting = em.GetComponentData<PropertyRenter>(housed[i]);
                    var home = renting.m_Property;
                    if (home == Entity.Null || !em.HasComponent<ResidentialProperty>(home) || !em.HasComponent<Building>(home) || !em.HasComponent<PrefabRef>(home)) continue;
                    var members = em.GetBuffer<HouseholdCitizen>(housed[i], true);
                    if (members.Length == 0) continue;
                    int children = 0, happy = 0;
                    for (int m = 0; m < members.Length; m++)
                    {
                        if (!em.HasComponent<Citizen>(members[m].m_Citizen)) continue;
                        var c = em.GetComponentData<Citizen>(members[m].m_Citizen);
                        happy += c.Happiness;
                        if (c.GetAge() == CitizenAge.Child) children++;
                    }
                    if (!qualities.TryGetValue(home, out var q))
                        qualities[home] = q = adapter.Quality(home, em.GetComponentData<PrefabRef>(home).m_Prefab, em.GetComponentData<Building>(home));
                    double score = HomeScoreAdapter.Score(q, members.Length, children, happy / members.Length);
                    scoreSum += score; view.ResidentScores.Add(score);
                    costSum += renting.m_Rent + BillsAt(home);
                    n++;
                }
                view.Residents = n;
                view.ResidentScores.Sort();
                if (n > 0) view.Typical = new HomeDeal { Score = scoreSum / n, Cost = costSum / n };
            }
            return view;
        }

        // A neighbour on the same street to borrow per-building factors from.
        public Entity Neighbour(Entity edge)
        {
            if (edge == Entity.Null) return Entity.Null;
            var em = EntityManager;
            using var entities = homes.ToEntityArray(Allocator.Temp);
            foreach (var b in entities)
                if (em.GetComponentData<Building>(b).m_RoadEdge == edge && !em.HasComponent<UnderConstruction>(b)) return b;
            return Entity.Null;
        }

        // The highest rent per home at which a proposed building would fill.
        public double? ProposalFillPrice(View view, Entity prefab, Building location, double maxRent)
        {
            if (!EntityManager.HasComponent<BuildingPropertyData>(prefab)) return null;
            int units = EntityManager.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential);
            if (units <= 0 || view.Seekers.Count == 0) return null;
            var quality = adapter.Quality(Neighbour(location.m_RoadEdge), prefab, location);
            view.EnsureMatrix(); // fix the standing options' scores before the proposal is added
            view.Options.Add(new HomeOption { Units = units, Rent = 0, Bills = costs.HomeBills(Entity.Null, prefab, view.Economy) });
            view.Qualities.Add(quality);
            try
            {
                view.PrepareProposal();
                return HomeMarket.FillPrice(view.Seekers, view.Options, view.Options.Count - 1, view.ScoreWithProposal, view.Valuation, view.Typical,
                    Math.Max(maxRent, view.MaxRent));
            }
            finally
            {
                view.Options.RemoveAt(view.Options.Count - 1);
                view.Qualities.RemoveAt(view.Qualities.Count - 1);
            }
        }

        // The highest rent one more home like an existing building would fetch.
        public double? OneMoreFillPrice(View view, Entity like)
        {
            var offers = OneMoreOffers(view, like);
            return offers.Count > 0 ? offers[0] : (double?)null;
        }

        // The game's quality figures for a building's homes, for scoring it for a household.
        public HomeScoreAdapter.OptionQuality QualityOf(Entity building) =>
            adapter.Quality(building, EntityManager.GetComponentData<PrefabRef>(building).m_Prefab, EntityManager.GetComponentData<Building>(building));

        // What each recent seeker would offer for one more home like an existing
        // building, highest first.
        public List<double> OneMoreOffers(View view, Entity like)
        {
            var em = EntityManager;
            if (view.Seekers.Count == 0 || !em.HasComponent<PrefabRef>(like)) return new List<double>();
            view.Outcomes ??= HomeMarket.Settle(view.Seekers, view.Options, view.Score);
            view.References ??= HomeMarket.References(view.Seekers, view.Outcomes, view.Valuation, view.Typical);
            var quality = adapter.Quality(like, em.GetComponentData<PrefabRef>(like).m_Prefab, em.GetComponentData<Building>(like));
            return HomeMarket.Offers(view.Seekers, view.Outcomes, view.References,
                h => HomeScoreAdapter.Score(quality, view.Households[h].Size, view.Households[h].Children, view.Households[h].Happiness),
                costs.HomeBills(like, em.GetComponentData<PrefabRef>(like).m_Prefab, view.Economy), view.Valuation, Math.Max(1, view.MaxRent));
        }

        // What each recent seeker would offer for a home like the typical resident's,
        // with the typical bills taken as none: a reading of what homes are worth to
        // the households looking, to set beside the rents paid. Sorted, lowest first.
        public List<double> OffersForTypical(View view)
        {
            var offers = new List<double>();
            if (!view.Typical.HasValue) return offers;
            view.Outcomes ??= HomeMarket.Settle(view.Seekers, view.Options, view.Score);
            view.References ??= HomeMarket.References(view.Seekers, view.Outcomes, view.Valuation, view.Typical);
            for (int h = 0; h < view.Seekers.Count; h++)
            {
                // A touch better than the typical home, so that a household with none prefers it.
                var bid = view.Valuation.Bid(view.Seekers[h], view.Typical.Value.Score + 0.001, 0, view.References[h], Math.Max(1, view.MaxRent));
                if (bid.HasValue && view.Typical.Value.Score > view.Outcomes[h].Score) offers.Add(bid.Value);
            }
            offers.Sort();
            return offers;
        }
    }
}
