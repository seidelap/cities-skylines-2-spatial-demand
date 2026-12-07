using System;
using System.Collections.Generic;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Shared read-only service: how long the trip to work takes from every street with
    // homes, for one workplace, by the game's own route search (see TravelTimeService).
    // One search from the workplace reaches a home like those on each street; its answer
    // is a row, the time from that workplace to every home street. Workplaces on one
    // street share a row, with and without a car. Home choice and the market land value
    // check use the same rows, so a household's commute from a home is the same wherever
    // it is weighed. A home street the search did not reach within two hours counts as
    // further: two and a half hours.
    public partial class CommuteTable : GameSystemBase
    {
        // Time to work from each home street, by the street's index here, in the game's
        // commute units; NaN for one not reached. A street added after the search has no
        // time yet and counts as not reached until the row is searched again.
        public sealed class Row
        {
            public float[] Times = Array.Empty<float>();
            public double At(int index) => index >= 0 && index < Times.Length && !float.IsNaN(Times[index]) ? Times[index] : Beyond;
        }

        // A home street not reached within the search's reach.
        public const double Beyond = TravelTimeService.MaxUnits * 1.25;
        // The home streets are read again this often.
        private const uint StreetFrames = 4096;

        private SimulationSystem simulation = null!;
        private TravelTimeService travel = null!;
        private EntityQuery homes;
        // Each home street's index, and by index the finished home building that stands for
        // it. A street keeps its index while the city is loaded, so rows stay in step; one
        // that goes keeps its slot.
        private readonly Dictionary<Entity, int> index = new Dictionary<Entity, int>();
        private readonly List<Entity> likes = new List<Entity>();
        private Entity[] targets = Array.Empty<Entity>();
        private uint streetsFrame = uint.MaxValue;
        // The building a search from a work street starts at, and the rows by work street and car.
        private readonly Dictionary<Entity, Entity> origins = new Dictionary<Entity, Entity>();
        private readonly Dictionary<(Entity street, bool car), Row> rows = new Dictionary<(Entity, bool), Row>();
        public long Asked, Waited;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            travel = World.GetOrCreateSystemManaged<TravelTimeService>();
            homes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<ResidentialProperty>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>(), ComponentType.ReadOnly<UnderConstruction>() },
            });
            Enabled = false;
        }

        protected override void OnUpdate() { }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            index.Clear(); likes.Clear(); targets = Array.Empty<Entity>(); origins.Clear(); rows.Clear();
            streetsFrame = uint.MaxValue;
            Asked = Waited = 0;
        }

        private void ReadStreets()
        {
            uint frame = simulation.frameIndex;
            if (streetsFrame != uint.MaxValue && unchecked(frame - streetsFrame) < StreetFrames) return;
            streetsFrame = frame;
            var em = EntityManager;
            bool changed = false;
            using var entities = homes.ToEntityArray(Allocator.Temp);
            using var datas = homes.ToComponentDataArray<Building>(Allocator.Temp);
            for (int i = 0; i < entities.Length; i++)
            {
                var street = datas[i].m_RoadEdge;
                if (street == Entity.Null) continue;
                if (!index.TryGetValue(street, out int at))
                {
                    index[street] = likes.Count;
                    likes.Add(entities[i]);
                    changed = true;
                }
                // A street keeps the building that stands for it while that one stands.
                else if (!em.Exists(likes[at]) || em.HasComponent<Deleted>(likes[at]))
                {
                    likes[at] = entities[i];
                    changed = true;
                }
            }
            // A new list for the searches asked from now on; those under way keep theirs.
            if (changed) targets = likes.ToArray();
        }

        // A home street's index for Row.At; -1 for a street with no finished homes.
        public int IndexOf(Entity homeStreet)
        {
            ReadStreets();
            return index.TryGetValue(homeStreet, out int at) ? at : -1;
        }

        // The building a worker goes to: the premises of a company, or the workplace itself.
        public bool WorkBuilding(Entity workplace, out Entity building)
        {
            var em = EntityManager;
            building = Entity.Null;
            if (workplace == Entity.Null || !em.Exists(workplace)) return false;
            building = em.HasComponent<PropertyRenter>(workplace) ? em.GetComponentData<PropertyRenter>(workplace).m_Property : workplace;
            return building != Entity.Null && em.Exists(building) && em.HasComponent<Building>(building) && !em.HasComponent<Game.Objects.OutsideConnection>(workplace);
        }

        // The times to work from every home street, for a workplace's building, with or
        // without a car. False until the first search for its street is answered: it is
        // then asked for. An older row is used while a newer one is searched.
        // Call from the main thread after completing jobs.
        public bool TryRow(Entity workBuilding, bool car, out Row row)
        {
            row = null!;
            var em = EntityManager;
            if (workBuilding == Entity.Null || !em.Exists(workBuilding) || !em.HasComponent<Building>(workBuilding)) return false;
            ReadStreets();
            var street = em.GetComponentData<Building>(workBuilding).m_RoadEdge;
            if (street == Entity.Null) return false;
            if (!origins.TryGetValue(street, out var origin) || !em.Exists(origin) || em.HasComponent<Deleted>(origin)) origins[street] = origin = workBuilding;
            Asked++;
            if (!travel.TryGetRow(origin, targets, car, out var times) || times == null) { Waited++; return false; }
            var key = (street, car);
            if (!rows.TryGetValue(key, out row) || row.Times != times) rows[key] = row = new Row { Times = times };
            return true;
        }

        public int HomeStreets => index.Count;
        public int Rows => rows.Count;

        // What an hour of a job pays, for valuing the time spent commuting: the wage over
        // the hours of the working day.
        public static double HourlyPay(int level, bool cityService, EconomyParameterData economy)
        {
            double hours = 24 * ((economy.m_WorkDayEnd - economy.m_WorkDayStart + 1) % 1);
            return economy.GetWage(level, cityService) / Math.Max(1, hours);
        }

        // One household's workers in the city: the building each goes to work in and what
        // an hour of the job pays. Work outside the city does not count.
        public struct Commuter { public Entity Building; public double HourlyPay; }

        public List<Commuter> Commuters(DynamicBuffer<Game.Citizens.HouseholdCitizen> members, EconomyParameterData economy)
        {
            var em = EntityManager;
            var list = new List<Commuter>(2);
            for (int i = 0; i < members.Length; i++)
            {
                var citizen = members[i].m_Citizen;
                if (!em.HasComponent<Game.Citizens.Worker>(citizen)) continue;
                var worker = em.GetComponentData<Game.Citizens.Worker>(citizen);
                if (!WorkBuilding(worker.m_Workplace, out var building)) continue;
                bool cityService = !em.HasComponent<CompanyData>(worker.m_Workplace);
                list.Add(new Commuter { Building = building, HourlyPay = HourlyPay(worker.m_Level, cityService, economy) });
            }
            return list;
        }

        // Each worker's row, in the same order; false if any is not known yet.
        public bool TryRows(List<Commuter> commuters, bool car, out Row[] found)
        {
            found = new Row[commuters.Count];
            bool all = true;
            for (int i = 0; i < commuters.Count; i++)
                if (!TryRow(commuters[i].Building, car, out found[i])) all = false;
            return all;
        }

        // What getting to work from a home street costs a household a day, as money: each
        // worker's trip valued as job choice values it.
        public double Cost(List<Commuter> commuters, Row[] rows, Entity homeStreet, double valueShare)
        {
            double sum = 0;
            int at = commuters.Count > 0 ? IndexOf(homeStreet) : -1;
            for (int i = 0; i < commuters.Count; i++)
                sum += HomeCommute.Trip(rows[i].At(at), commuters[i].HourlyPay, valueShare);
            return sum;
        }
    }
}
