using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Economy;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Capability: home choice by score, rent and commute. The game has a household that
    // looks for a home take the free home with the best home score its route search
    // finds from the first worker's workplace; rent only has to be below its income.
    // Here a household that starts to look compares every free home in the city, the
    // home it has, and leaving the city, by one figure: the game's home score plus the
    // game's wellbeing for what its income leaves each member after rent, the home's
    // bills and the commute of every worker (time counted as money, as job choice counts
    // it, from the same route searches). It is the same figure, and the same rule, the
    // market land value check prices homes by, so a home a household prefers at one rent
    // it also bids for, and a cheaper home is worth more to it than a dearer one that is
    // otherwise the same. Staying counts the same reluctance to move as there.
    //
    // It takes households with a home that start a search, just before the game's own
    // search does. Households with no home, households the game supports, and households
    // some of whose commutes are not known yet are left to the game.
    //
    // Observe logs what households would do and, a while later, what the game had them
    // do. Apply moves them, through the game's own rent queue, or has them leave, and
    // ends their search so the game's does not run. Nothing is saved.
    public partial class HomeChoiceSystem : CapabilitySystem
    {
        // At most this many households an update; the rest are left to the game.
        private const int MaxPerUpdate = 256;
        // A home's quality is read again after this many frames.
        private const uint QualityFrames = 1024, CompareFrames = 4096, SummaryFrames = 16384;
        private const int MaxPending = 20000;

        private SimulationSystem simulation = null!;
        private HousingProjection housing = null!;
        private HomeScoreAdapter adapter = null!;
        private HouseholdCosts costs = null!;
        private CommuteTable commute = null!;
        private TaxSystem taxes = null!;
        private PropertyProcessingSystem processing = null!;
        private EndFrameBarrier barrier = null!;
        private EntityQuery seekers, freeHomes, economyQuery;

        private readonly Dictionary<Entity, (HomeScoreAdapter.OptionQuality quality, uint frame)> qualities = new Dictionary<Entity, (HomeScoreAdapter.OptionQuality, uint)>();

        private enum Choice { Stay, Move, Leave }
        private struct Decision { public uint Frame; public Choice Choice; public Entity From, To; }
        // Observe: decisions waiting to be set against what the game did.
        private readonly Dictionary<Entity, Decision> pending = new Dictionary<Entity, Decision>();
        private long judged, stays, moves, leaves, waiting, supported, overflow;
        private long agreeStay, agreeMove, agreeLeave, gameMovedElsewhere, gameStayed, gameLeft, gameStillLooking;
        private uint lastSummary;
        private int examples;

        protected override string CapabilityName => "home-choice";
        protected override CapabilityMode RequestedMode => Mod.Settings?.HomeChoice ?? CapabilityMode.Off;
        // The game's own home search runs every 16 frames; this runs just before it.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            housing = World.GetOrCreateSystemManaged<HousingProjection>();
            adapter = World.GetOrCreateSystemManaged<HomeScoreAdapter>();
            costs = World.GetOrCreateSystemManaged<HouseholdCosts>();
            commute = World.GetOrCreateSystemManaged<CommuteTable>();
            taxes = World.GetOrCreateSystemManaged<TaxSystem>();
            processing = World.GetOrCreateSystemManaged<PropertyProcessingSystem>();
            barrier = World.GetOrCreateSystemManaged<EndFrameBarrier>();
            // As the game's own search takes them: households with a home that are looking
            // and have not started a route search.
            seekers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Household>(), ComponentType.ReadOnly<HouseholdCitizen>(), ComponentType.ReadOnly<PropertySeeker>(), ComponentType.ReadOnly<PropertyRenter>() },
                None = new[]
                {
                    ComponentType.ReadOnly<HomelessHousehold>(), ComponentType.ReadOnly<MovingAway>(), ComponentType.ReadOnly<TouristHousehold>(),
                    ComponentType.ReadOnly<CommuterHousehold>(), ComponentType.ReadOnly<PathInformations>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(),
                },
            });
            freeHomes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<ResidentialProperty>(), ComponentType.ReadOnly<PropertyOnMarket>() },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(),
                    ComponentType.ReadOnly<Condemned>(), ComponentType.ReadOnly<UnderConstruction>(),
                },
            });
            economyQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
        }

        protected override void ForgetCity()
        {
            qualities.Clear(); pending.Clear();
            judged = stays = moves = leaves = waiting = supported = overflow = 0;
            agreeStay = agreeMove = agreeLeave = gameMovedElsewhere = gameStayed = gameLeft = gameStillLooking = 0;
            examples = 0;
        }

        protected override void SwitchedOff() => ForgetCity();

        public override void Release() { }
        public override void Maintain() { }

        private HomeScoreAdapter.OptionQuality Quality(Entity building, uint frame)
        {
            if (qualities.TryGetValue(building, out var kept) && unchecked(frame - kept.frame) < QualityFrames) return kept.quality;
            var em = EntityManager;
            var q = adapter.Quality(building, em.GetComponentData<PrefabRef>(building).m_Prefab, em.GetComponentData<Building>(building));
            qualities[building] = (q, frame);
            return q;
        }

        private sealed class FreeHome
        {
            public Entity Building, Street;
            public int Free;
            public double Rent, Bills;
            public HomeScoreAdapter.OptionQuality Quality;
        }

        public override void Run(bool apply)
        {
            uint frame = simulation.frameIndex;
            if (!apply) Compare(frame);
            Summary(frame);
            if (seekers.IsEmpty || economyQuery.IsEmptyIgnoreFilter) return;
            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            using var households = seekers.ToEntityArray(Allocator.Temp);
            if (households.Length == 0) return;
            if (!housing.Ready()) return;
            var economy = economyQuery.GetSingleton<EconomyParameterData>();
            var valuation = housing.Valuation();
            double share = Mod.Settings?.CommuteValueShare ?? 0.5;
            costs.Refresh(frame);

            // Every free home in the city at its asking rent.
            var free = new List<FreeHome>();
            using (var buildings = freeHomes.ToEntityArray(Allocator.Temp))
                foreach (var b in buildings)
                {
                    var prefab = em.GetComponentData<PrefabRef>(b).m_Prefab;
                    if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                    int units = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties(Game.Zones.AreaType.Residential);
                    int taken = 0;
                    if (em.HasBuffer<Renter>(b))
                        foreach (var r in em.GetBuffer<Renter>(b, true))
                            if (em.HasComponent<Household>(r.m_Renter)) taken++;
                    if (units - taken <= 0) continue;
                    var data = em.GetComponentData<Building>(b);
                    free.Add(new FreeHome
                    {
                        Building = b, Street = data.m_RoadEdge, Free = units - taken,
                        Rent = em.GetComponentData<PropertyOnMarket>(b).m_AskingRent,
                        Bills = costs.HomeBills(b, prefab, economy), Quality = Quality(b, frame),
                    });
                }

            var workers = GetComponentLookup<Worker>(true);
            var citizens = GetComponentLookup<Citizen>(true);
            var health = GetComponentLookup<HealthProblem>(true);
            var students = GetComponentLookup<Game.Citizens.Student>(true);
            var owned = GetBufferLookup<Game.Vehicles.OwnedVehicle>(true);
            var cars = GetComponentLookup<Game.Vehicles.PersonalCar>(true);
            var rates = taxes.GetTaxRates();
            NativeQueue<RentAction> rentQueue = default;
            bool haveQueue = false;
            EntityCommandBuffer buffer = default;
            bool haveBuffer = false;

            int count = Math.Min(households.Length, MaxPerUpdate);
            overflow += households.Length - count;
            int n = free.Count;
            var rents = new double[n + 1];
            for (int i = 0; i < n; i++) rents[i] = free[i].Rent;
            for (int i = 0; i < count; i++)
            {
                var household = households[i];
                var members = em.GetBuffer<HouseholdCitizen>(household, true);
                if (members.Length == 0) continue;
                var renting = em.GetComponentData<PropertyRenter>(household);
                var home = renting.m_Property;
                if (home == Entity.Null || !em.Exists(home) || !em.HasComponent<ResidentialProperty>(home) || !em.HasComponent<Building>(home)) continue;
                if (CitizenUtils.IsHouseholdNeedSupport(members, ref citizens, ref students)) { supported++; continue; }
                var commuters = commute.Commuters(members, economy);
                bool car = CitizenUtils.HouseholdHasCar(household, owned, cars);
                var rows = Array.Empty<CommuteTable.Row>();
                if (commuters.Count > 0 && !commute.TryRows(commuters, car, out rows)) { waiting++; continue; }

                int children = 0, happy = 0;
                for (int m = 0; m < members.Length; m++)
                {
                    if (!citizens.HasComponent(members[m].m_Citizen)) continue;
                    var citizen = citizens[members[m].m_Citizen];
                    happy += citizen.Happiness;
                    if (citizen.GetAge() == CitizenAge.Child) children++;
                }
                int happiness = happy / members.Length;
                var homeStreet = em.GetComponentData<Building>(home).m_RoadEdge;
                var homePrefab = em.GetComponentData<PrefabRef>(home).m_Prefab;
                // The free homes, then the home it has.
                var chooser = new HomeChooser
                {
                    Places = Enumerable.Range(0, n + 1).ToArray(),
                    Scores = new double[n + 1], Bills = new double[n + 1], Commutes = new double[n + 1],
                    Current = n,
                };
                for (int k = 0; k < n; k++)
                {
                    var f = free[k];
                    // A home taken by a household judged earlier in this update is left out.
                    if (f.Free <= 0 || f.Building == home) { chooser.Scores[k] = double.NegativeInfinity; chooser.Bills[k] = double.PositiveInfinity; continue; }
                    chooser.Scores[k] = HomeScoreAdapter.Score(f.Quality, members.Length, children, happiness);
                    chooser.Bills[k] = f.Bills;
                    chooser.Commutes[k] = CommuteTable.Cost(commuters, rows, f.Street, share);
                }
                chooser.Scores[n] = HomeScoreAdapter.Score(Quality(home, frame), members.Length, children, happiness);
                chooser.Bills[n] = costs.HomeBills(home, homePrefab, economy);
                chooser.Commutes[n] = CommuteTable.Cost(commuters, rows, homeStreet, share);
                rents[n] = renting.m_Rent;
                chooser.Seeker = new HomeSeeker
                {
                    Income = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates),
                    Size = members.Length, Happiness = happiness,
                    CurrentScore = chooser.Scores[n], CurrentCost = renting.m_Rent + chooser.Bills[n], CurrentCommute = chooser.Commutes[n],
                };
                chooser.Outside = valuation.LeaveWorth(chooser.Seeker, null);
                int pick = HomeAuction.Choose(valuation, chooser, rents, out double value, out double second);
                var choice = pick < 0 ? Choice.Leave : pick == n ? Choice.Stay : Choice.Move;
                var to = choice == Choice.Move ? free[pick].Building : Entity.Null;
                judged++;
                if (choice == Choice.Stay) stays++; else if (choice == Choice.Move) moves++; else leaves++;
                if (examples < 6 && choice != Choice.Stay)
                {
                    examples++;
                    Mod.Log.Info($"home-choice {(apply ? "" : "would ")}{(choice == Choice.Move ? "move" : "leave")}: household {household.Index} of {members.Length}, income {chooser.Seeker.Income:F0}, happiness {happiness}; " +
                                 $"home now score {chooser.Scores[n]:F0}, rent {renting.m_Rent}, bills {chooser.Bills[n]:F0}, commute {chooser.Commutes[n]:F1} a day, worth {HomeAuction.Value(valuation, chooser, n, rents[n]):F0}; " +
                                 (choice == Choice.Move ? $"new home score {chooser.Scores[pick]:F0}, rent {rents[pick]:F0}, bills {chooser.Bills[pick]:F0}, commute {chooser.Commutes[pick]:F1}, worth {value:F0}; " : "") +
                                 $"leaving worth {chooser.Outside?.ToString("F0") ?? "?"}; {n} free homes compared");
                }
                if (choice == Choice.Move) free[pick].Free--;
                if (!apply)
                {
                    if (pending.Count < MaxPending) pending[household] = new Decision { Frame = frame, Choice = choice, From = home, To = to };
                    continue;
                }
                if (choice == Choice.Move)
                {
                    if (!haveQueue) { rentQueue = processing.GetRentActionQueue(out var deps); deps.Complete(); haveQueue = true; }
                    rentQueue.Enqueue(new RentAction { m_Property = to, m_Renter = household });
                }
                else if (choice == Choice.Leave)
                {
                    if (!haveBuffer) { buffer = barrier.CreateCommandBuffer(); haveBuffer = true; }
                    CitizenUtils.HouseholdMoveAway(buffer, household, MoveAwayReason.NotHappy);
                }
                // The household has chosen; the game's own search does not run for it.
                em.SetComponentEnabled<PropertySeeker>(household, false);
            }
        }

        // Observe: what the game did with each household judged a while ago.
        private uint lastCompare;
        private void Compare(uint frame)
        {
            if (pending.Count == 0 || unchecked(frame - lastCompare) < 256) return;
            lastCompare = frame;
            var em = EntityManager;
            List<Entity>? done = null;
            foreach (var kv in pending)
            {
                if (unchecked(frame - kv.Value.Frame) < CompareFrames) continue;
                (done ??= new List<Entity>()).Add(kv.Key);
                var h = kv.Key;
                var d = kv.Value;
                bool gone = !em.Exists(h) || em.HasComponent<MovingAway>(h) || em.HasComponent<Deleted>(h);
                var now = !gone && em.HasComponent<PropertyRenter>(h) ? em.GetComponentData<PropertyRenter>(h).m_Property : Entity.Null;
                bool looking = !gone && em.HasComponent<PropertySeeker>(h) && em.IsComponentEnabled<PropertySeeker>(h);
                if (gone) { gameLeft++; if (d.Choice == Choice.Leave) agreeLeave++; }
                else if (now == d.From) { if (looking) gameStillLooking++; else gameStayed++; if (d.Choice == Choice.Stay) agreeStay++; }
                else { gameMovedElsewhere++; if (d.Choice == Choice.Move && now == d.To) agreeMove++; }
            }
            if (done != null) foreach (var h in done) pending.Remove(h);
        }

        private void Summary(uint frame)
        {
            if (unchecked(frame - lastSummary) < SummaryFrames) return;
            lastSummary = frame;
            if (judged == 0 && waiting == 0 && supported == 0) return;
            long compared = gameLeft + gameStayed + gameStillLooking + gameMovedElsewhere;
            Mod.Log.Info($"home-choice {(Applied ? "applied" : "observed")}: {judged} households judged as they started to look: {stays} stay, {moves} move, {leaves} leave the city; " +
                         $"left to the game: {waiting} waiting for commute times, {supported} supported, {overflow} beyond {MaxPerUpdate} an update" +
                         (Applied ? "" : $"; of {compared} looked at again later, the game had {gameStayed} stay ({gameStillLooking} more still looking), {gameMovedElsewhere} move and {gameLeft} leave; " +
                                         $"the same choice for {agreeStay} that stay, {agreeMove} that move (to the same building), {agreeLeave} that leave"));
        }
    }
}
