using System;
using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Shared read-only service: the move-in projection. Recent home seekers take, in
    // turn, the best-scoring home they can afford among homes free now, homes under
    // construction (as if finished), and a proposal. From that it answers "at what rent
    // would this fill?". It never writes to the game.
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
            public double[]? Outcomes;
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
        private EntityQuery homes;
        private HomeScoreAdapter adapter = null!;
        private HouseholdCosts costs = null!;
        private SeekerRecorder recorder = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            adapter = World.GetOrCreateSystemManaged<HomeScoreAdapter>();
            costs = World.GetOrCreateSystemManaged<HouseholdCosts>();
            recorder = World.GetOrCreateSystemManaged<SeekerRecorder>();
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
            var view = new View { Economy = economy };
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
                view.Options.Add(new HomeOption { Units = free, Rent = rent });
                view.Buildings.Add(building);
                view.Qualities.Add(adapter.Quality(building, prefab, data));
                if (building_) view.UnderConstruction += free; else view.FreeNow += free;
            }
            foreach (var s in recorder.Recent(MaxSeekers))
            {
                double current = double.NegativeInfinity;
                if (s.CurrentHome != Entity.Null && em.Exists(s.CurrentHome) && em.HasComponent<Building>(s.CurrentHome) &&
                    em.HasComponent<PrefabRef>(s.CurrentHome))
                {
                    var q = adapter.Quality(s.CurrentHome, em.GetComponentData<PrefabRef>(s.CurrentHome).m_Prefab, em.GetComponentData<Building>(s.CurrentHome));
                    current = HomeScoreAdapter.Score(q, s.Size, s.Children, s.Happiness);
                }
                view.Households.Add(s);
                view.Seekers.Add(new HomeSeeker { Income = s.Income, Spending = s.Spending, NeedsSupport = s.NeedsSupport, CurrentScore = current });
                view.MaxRent = Math.Max(view.MaxRent, s.Income);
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
            view.Options.Add(new HomeOption { Units = units, Rent = 0 });
            view.Qualities.Add(quality);
            try
            {
                view.PrepareProposal();
                return HomeMarket.FillPrice(view.Seekers, view.Options, view.Options.Count - 1, view.ScoreWithProposal, Math.Max(maxRent, view.MaxRent),
                    costs.HomeBills(Entity.Null, prefab, view.Economy));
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
            var em = EntityManager;
            if (view.Seekers.Count == 0 || !em.HasComponent<PrefabRef>(like)) return null;
            view.Outcomes ??= HomeMarket.Outcomes(view.Seekers, view.Options, view.Score);
            var quality = adapter.Quality(like, em.GetComponentData<PrefabRef>(like).m_Prefab, em.GetComponentData<Building>(like));
            var outcomes = view.Outcomes;
            return HomeMarket.SingleUnitFillPrice(view.Seekers, outcomes,
                h => HomeScoreAdapter.Score(quality, view.Households[h].Size, view.Households[h].Children, view.Households[h].Happiness),
                Math.Max(1, view.MaxRent), costs.HomeBills(like, em.GetComponentData<PrefabRef>(like).m_Prefab, view.Economy));
        }
    }
}
