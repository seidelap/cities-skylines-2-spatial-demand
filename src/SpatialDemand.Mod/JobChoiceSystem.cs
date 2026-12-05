using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Serialization.Entities;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Citizens;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Pathfind;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Transform = Game.Objects.Transform;

namespace SpatialDemand.Mod
{
    // Capability: job choice by pay and commute. The game gives a person the nearest
    // open job at their level and never looks at pay; people in work look again only
    // when they are working below their education. Here a person compares every job
    // open to them nearby, the one they have, and not working, by the household's
    // wellbeing from money (the game's own wellbeing for spare money a day per person),
    // with the time spent commuting counted as money at a share of the job's hourly
    // pay. Pay is the wage after income tax, the local wage premium where local wages
    // are applied, and the worker's share of the company's daily payout to its staff.
    // Changing jobs takes a reluctance to beat, so nearly equal jobs do not swap people
    // back and forth.
    //
    // Travel is the game's own: the time its route search gives for the trip from the
    // home to the workplace (see TravelTimeService), for the job a person has as for
    // every other. A person some of whose trips are not known yet is looked at again
    // once they are; a job search answer for such a person is left as the game gave it.
    //
    // Two places: the game's own job search, whose answer is judged just before the
    // game acts on it (and changed to the best choice), and a sweep that looks at a
    // few hundred people at a time, in work or not, so that people in work move too.
    // The sweep looks at a person in work every three game days and at one out of work
    // every day. After a change of job, or a first one, a person keeps it for a game
    // year: they are not looked at, and the game's own search cannot move them. Leaving
    // a job takes the same reluctance as moving home; taking one from out of work takes
    // none. Not working brings the unemployment benefit only for the days a person has
    // left of it, averaged over a year.
    //
    // Observe logs what people would do. Apply moves them. Release has nothing to hand
    // back. Each company's cash, averaged over about a day, is what its payout is
    // judged by, and when each person was last looked at and last changed jobs; these
    // are saved with the city.
    public partial class JobChoiceSystem : CapabilitySystem, IDefaultSerializable
    {
        private const int SaveFormat = 3;
        private readonly Dictionary<Entity, uint> lastLooked = new Dictionary<Entity, uint>();
        private struct Change { public uint Frame; public Entity To; }
        private readonly Dictionary<Entity, Change> changed = new Dictionary<Entity, Change>();
        private long cooling, refused;
        private struct Cash { public double Average; public uint Frame; }
        private readonly Dictionary<Entity, Cash> cash = new Dictionary<Entity, Cash>();
        private EntityQuery payers;
        private uint lastCashFrame = uint.MaxValue;
        // At most this many people judged a sweep; people not yet due are passed over, and
        // there are enough sweeps to go round the city four times a day.
        private const int PeoplePerSweep = 300, SweepsPerRound = (int)(GameReads.FramesPerDay / 4 / 1024);
        private const int NearestJobs = 24;
        // Wellbeing points a change has to gain: the same reluctance as moving home.
        private static readonly double Reluctance = JobChoice.SwitchPenalty(new HomeValuation());

        private sealed class Vacancy
        {
            public Entity Workplace, Prefab, Building;
            public float3 Position;
            public FreeWorkplaces Free;
            public bool CityService;
            public double PayoutPerWorker;
            public int Employees;
        }

        private sealed class Option
        {
            public Vacancy? Job;          // null: not working
            public bool Current;
            public int Level;
            public float CommuteUnits;
            public JobOption Money = new JobOption();
            public double Score;
        }

        private SimulationSystem simulation = null!;
        private TaxSystem taxes = null!;
        private HomeScoreAdapter adapter = null!;
        private HouseholdCosts costs = null!;
        private EntityQuery people, vacanciesQuery, searches, economyQuery;
        private int cursor;
        private TravelTimeService travel = null!;
        private long waited, searchLeft, searchHeld;
        private uint vacanciesFrame = uint.MaxValue;
        private List<Vacancy> vacancies = new List<Vacancy>();
        private long looked, moved, quit, wouldMove, wouldQuit, stayed, searchJudged, searchChanged;
        private uint lastSummary;
        private int examples;

        protected override string CapabilityName => "job-choice";
        protected override CapabilityMode RequestedMode => Mod.Settings?.JobChoice ?? CapabilityMode.Off;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 1024;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            taxes = World.GetOrCreateSystemManaged<TaxSystem>();
            adapter = World.GetOrCreateSystemManaged<HomeScoreAdapter>();
            costs = World.GetOrCreateSystemManaged<HouseholdCosts>();
            travel = World.GetOrCreateSystemManaged<TravelTimeService>();
            people = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Citizen>(), ComponentType.ReadOnly<HouseholdMember>() },
                None = new[] { ComponentType.ReadOnly<Game.Citizens.Student>(), ComponentType.ReadOnly<HealthProblem>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            vacanciesQuery = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<FreeWorkplaces>(), ComponentType.ReadOnly<WorkProvider>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Employee>() },
                None = new[] { ComponentType.ReadOnly<Game.Objects.OutsideConnection>(), ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<MovingAway>() },
            });
            searches = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<JobSeeker>(), ComponentType.ReadOnly<Owner>(), ComponentType.ReadWrite<PathInformation>() },
                None = new[] { ComponentType.ReadOnly<Deleted>() },
            });
            economyQuery = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>());
            payers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<Employee>(), ComponentType.ReadOnly<Resources>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
        }

        public void SetDefaults(Context context) => cash.Clear();

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            var em = EntityManager;
            var live = cash.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(SaveFormat);
            writer.Write(live.Count);
            foreach (var kv in live) { writer.Write(kv.Key); writer.Write(kv.Value.Average); writer.Write(kv.Value.Frame); }
            var looked = lastLooked.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(looked.Count);
            foreach (var kv in looked) { writer.Write(kv.Key); writer.Write(kv.Value); }
            var moves = changed.Where(kv => em.Exists(kv.Key)).ToList();
            writer.Write(moves.Count);
            foreach (var kv in moves) { writer.Write(kv.Key); writer.Write(kv.Value.Frame); }
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            cash.Clear(); lastLooked.Clear(); changed.Clear();
            reader.Read(out int format);
            // Format 1 had the companies' cash only; format 2 added the last looks.
            if (format != 1 && format != 2 && !KnownFormat(CapabilityName, format, SaveFormat)) return;
            reader.Read(out int count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity company); reader.Read(out double average); reader.Read(out uint frame);
                if (company != Entity.Null) cash[company] = new Cash { Average = average, Frame = frame };
            }
            if (format >= 2)
            {
                reader.Read(out int people);
                for (int i = 0; i < people; i++)
                {
                    reader.Read(out Entity citizen); reader.Read(out uint frame);
                    if (citizen != Entity.Null) lastLooked[citizen] = frame;
                }
            }
            if (format >= 3)
            {
                reader.Read(out int moves);
                for (int i = 0; i < moves; i++)
                {
                    reader.Read(out Entity citizen); reader.Read(out uint frame);
                    if (citizen != Entity.Null) changed[citizen] = new Change { Frame = frame };
                }
            }
            if (RequestedMode == CapabilityMode.Off) { cash.Clear(); lastLooked.Clear(); changed.Clear(); return; }
            Mod.Log.Info($"job-choice read {cash.Count} companies' average cash, {lastLooked.Count} people's last look and {changed.Count} recent job changes from the save (format {format})");
        }

        // Each company's cash into its average, at most every 256 frames.
        private void UpdateCash(uint frame)
        {
            if (lastCashFrame != uint.MaxValue && unchecked(frame - lastCashFrame) < 256) return;
            lastCashFrame = frame;
            var em = EntityManager;
            var seen = new HashSet<Entity>();
            using var entities = payers.ToEntityArray(Allocator.Temp);
            foreach (var c in entities)
            {
                seen.Add(c);
                double money = EconomyUtils.GetResources(Resource.Money, em.GetBuffer<Resources>(c, true));
                bool first = !cash.TryGetValue(c, out var before);
                double days = first ? 0 : unchecked(frame - before.Frame) / (double)GameReads.FramesPerDay;
                cash[c] = new Cash { Average = JobChoice.Smooth(before.Average, money, days, first), Frame = frame };
            }
            foreach (var gone in cash.Keys.Where(k => !seen.Contains(k)).ToList()) cash.Remove(gone);
        }

        // What each worker can expect from the company's payout a day: the game pays an
        // eighth of a company's cash a day in equal shares, judged by its average cash.
        private double Payout(Entity company, int staffAfter)
        {
            if (!cash.TryGetValue(company, out var c) || c.Average <= 0) return 0;
            return c.Average / 8.0 / Math.Max(1, staffAfter);
        }

        protected override void ForgetCity()
        {
            cursor = 0; vacancies.Clear(); vacanciesFrame = uint.MaxValue; cash.Clear(); lastLooked.Clear(); changed.Clear(); lastCashFrame = uint.MaxValue;
            // The status line counts from the load of the city it is about.
            cooling = refused = waited = searchLeft = searchHeld = 0;
            looked = moved = quit = wouldMove = wouldQuit = stayed = searchJudged = searchChanged = 0;
            prunedPeople = prunedJobs = prunedSkipped = prunedSecond = prunedTimed = prunedUnder = prunedMissed = prunedLate = 0;
            retimed = retimeBig = retimeFlip = forcedSecond = 0;
        }
        protected override void SwitchedOff() => ForgetCity();
        public override void Release() { }
        public override void Maintain() { }

        // The sweep: a few hundred people at a time, round the city.
        public override void Run(bool apply)
        {
            if (people.IsEmptyIgnoreFilter || economyQuery.IsEmptyIgnoreFilter) return;
            EntityManager.CompleteAllTrackedJobs();
            if (!adapter.Begin()) return;
            uint frame = simulation.frameIndex;
            var em = EntityManager;
            var economy = economyQuery.GetSingleton<EconomyParameterData>();
            costs.Refresh(frame);
            UpdateCash(frame);
            ReadVacancies(frame);
            using var all = people.ToEntityArray(Allocator.Temp);
            if (all.Length == 0) return;
            // On round the city. A person whose trips are not known yet has asked for them
            // and is judged on a later round, after the next morning's searches.
            int n = Math.Min(all.Length, Math.Max(PeoplePerSweep, (all.Length + SweepsPerRound - 1) / SweepsPerRound)), judgedNow = 0;
            for (int i = 0; i < n && judgedNow < PeoplePerSweep; i++)
            {
                if (cursor >= all.Length) cursor = 0;
                var citizen = all[cursor++];
                if (!Due(citizen, frame)) continue;
                Decide(citizen, null, apply, economy, out bool judged, out bool waiting);
                if (judged || waiting) judgedNow++;
                if (waiting) waited++;
            }
            if (unchecked(frame - lastSummary) >= 16384)
            {
                lastSummary = frame;
                examples = 0;
                foreach (var old in lastLooked.Where(kv => !em.Exists(kv.Key) || !JobChoice.Within(frame, kv.Value, JobChoice.CheckDays, GameReads.FramesPerDay)).Select(kv => kv.Key).ToList()) lastLooked.Remove(old);
                foreach (var old in changed.Where(kv => !em.Exists(kv.Key) || !JobChoice.Within(frame, kv.Value.Frame, JobChoice.CooldownDays, GameReads.FramesPerDay)).Select(kv => kv.Key).ToList()) changed.Remove(old);
                Mod.Log.Info($"job-choice status mode={Mode}: looked at {looked} people; moved {moved}, quit {quit}; would have moved {wouldMove}, would have quit {wouldQuit}; stayed {stayed}; " +
                             $"the game's job search answers judged {searchJudged}, changed {searchChanged}, held for their travel times {searchHeld}, left as given for want of a travel time {searchLeft}; " +
                             $"{vacancies.Count} workplaces with jobs open; people put off for want of a travel time {waited} times; " +
                             $"left alone for a change of job within the year {cooling} times, the game's moves refused for it {refused}; {changed.Count} recent changes and {lastLooked.Count} last looks remembered; " +
                             $"searched by best case: {prunedPeople} people with {prunedJobs} jobs open to them, {prunedSkipped} never searched for, a second search for {prunedSecond}; " +
                             $"{prunedTimed} jobs timed, {prunedUnder} of them quicker than their best case; in second searches {prunedMissed} first-search places not found again (their first time kept), " +
                             $"{prunedLate} jobs left out that might have won on the new times; " +
                             $"timed again {retimed} times (in {forcedSecond} second searches made only to time them again), changed on average {(retimed > 0 ? 100 * retimeChange / retimed : 0):F1}%, by more than 10% {retimeBig} times, the choice among them changed {retimeFlip} times");
            }
        }

        // A person in work who changed jobs within the year keeps the one they have.
        private bool Settled(Entity citizen, uint frame) =>
            EntityManager.HasComponent<Worker>(citizen) && changed.TryGetValue(citizen, out var move) &&
            JobChoice.Within(frame, move.Frame, JobChoice.CooldownDays, GameReads.FramesPerDay);

        // Whether the sweep is to look at a person now.
        private bool Due(Entity citizen, uint frame)
        {
            if (Settled(citizen, frame)) { cooling++; return false; }
            double days = EntityManager.HasComponent<Worker>(citizen) ? JobChoice.CheckDays : JobChoice.CheckDaysNotWorking;
            return !lastLooked.TryGetValue(citizen, out uint last) || !JobChoice.Within(frame, last, days, GameReads.FramesPerDay);
        }

        // The game's job search: called just before the game acts on its answers.
        internal void JudgeSearch()
        {
            if (Mode == CapabilityMode.Off || RequestedMode == CapabilityMode.Off || searches.IsEmptyIgnoreFilter) return;
            bool apply = Mode == CapabilityMode.Apply && RequestedMode == CapabilityMode.Apply;
            EntityManager.CompleteAllTrackedJobs();
            if (!adapter.Begin() || economyQuery.IsEmptyIgnoreFilter) return;
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            var economy = economyQuery.GetSingleton<EconomyParameterData>();
            UpdateCash(frame);
            ReadVacancies(frame);
            using var entities = searches.ToEntityArray(Allocator.Temp);
            foreach (var search in entities)
            {
                var path = em.GetComponentData<PathInformation>(search);
                if ((path.m_State & PathFlags.Pending) != 0) continue;
                var citizen = em.GetComponentData<Owner>(search).m_Owner;
                if (!em.Exists(citizen) || !em.HasComponent<Citizen>(citizen)) continue;
                Entity now = em.HasComponent<Worker>(citizen) ? em.GetComponentData<Worker>(citizen).m_Workplace : Entity.Null;
                // Changed jobs within the year: the game may not move them again.
                if (Settled(citizen, frame))
                {
                    if (path.m_Destination == Entity.Null || path.m_Destination == now || path.m_Destination == changed[citizen].To) continue;
                    refused++;
                    if (!apply) continue;
                    path.m_Destination = Entity.Null;
                    em.SetComponentData(search, path);
                    continue;
                }
                // A job outside the city is left to the game.
                if (path.m_Destination != Entity.Null && em.HasComponent<Game.Objects.OutsideConnection>(path.m_Destination)) { Moves(citizen, now, path.m_Destination, frame); continue; }
                var chosen = Decide(citizen, (path.m_Destination, path.m_Duration), false, economy, out bool judged, out bool waiting);
                if (waiting)
                {
                    // The commute times are not in yet. Under Apply a move the game would
                    // make for someone in work is held: the game's search ends with no
                    // change, they keep their job and search again later, and the sweep
                    // decides once the times are in. Someone out of work takes the job the
                    // game found: holding them would leave them out of work until the
                    // next morning's searches, and the city's jobs empty.
                    if (apply && now != Entity.Null && path.m_Destination != Entity.Null && path.m_Destination != now)
                    {
                        searchHeld++;
                        path.m_Destination = Entity.Null;
                        em.SetComponentData(search, path);
                        continue;
                    }
                    searchLeft++;
                }
                if (!judged || chosen == null) { Moves(citizen, now, path.m_Destination, frame); continue; }
                searchJudged++;
                // What the game would do with its own answer, and what is best. No answer,
                // or the job the person has, both leave the person as they are.
                bool gameLeaves = path.m_Destination == Entity.Null || path.m_Destination == now;
                Entity target = chosen.Job?.Workplace ?? Entity.Null;
                if (chosen.Current) target = now;
                if (chosen.Current && gameLeaves) continue;
                if (target == path.m_Destination) { Moves(citizen, now, target, frame); continue; }
                searchChanged++;
                if (!apply) { Moves(citizen, now, path.m_Destination, frame); continue; }
                // The game's hiring takes the destination and its travel time as they stand.
                if (chosen.Job == null && !chosen.Current && em.HasComponent<Worker>(citizen)) Quit(citizen);
                path.m_Destination = target;
                if (target != Entity.Null) path.m_Duration = chosen.CommuteUnits;
                em.SetComponentData(search, path);
                Moves(citizen, now, target, frame);
            }
        }

        // A search answer the game is about to act on: remember a change of job, from out
        // of work as much as from another one.
        private void Moves(Entity citizen, Entity now, Entity to, uint frame)
        {
            if (to != Entity.Null && to != now) changed[citizen] = new Change { Frame = frame, To = to };
        }

        // The workplaces with jobs open, read again every 256 frames.
        private void ReadVacancies(uint frame)
        {
            if (vacanciesFrame != uint.MaxValue && unchecked(frame - vacanciesFrame) < 256) return;
            vacanciesFrame = frame;
            var em = EntityManager;
            vacancies = new List<Vacancy>();
            using var entities = vacanciesQuery.ToEntityArray(Allocator.Temp);
            foreach (var w in entities)
            {
                var free = em.GetComponentData<FreeWorkplaces>(w);
                if (free.Count <= 0) continue;
                var building = em.HasComponent<PropertyRenter>(w) ? em.GetComponentData<PropertyRenter>(w).m_Property : w;
                if (building == Entity.Null || !em.HasComponent<Transform>(building)) continue;
                bool company = em.HasComponent<CompanyData>(w);
                int employees = em.GetBuffer<Employee>(w, true).Length;
                double payout = company ? Payout(w, employees + 1) : 0;
                vacancies.Add(new Vacancy
                {
                    Workplace = w, Prefab = em.GetComponentData<PrefabRef>(w).m_Prefab, Building = building, Position = em.GetComponentData<Transform>(building).m_Position,
                    Free = free, CityService = !company, PayoutPerWorker = payout, Employees = employees,
                });
            }
        }

        private bool Home(Entity citizen, out Entity household, out float3 position)
        {
            var em = EntityManager;
            position = default;
            household = em.GetComponentData<HouseholdMember>(citizen).m_Household;
            if (household == Entity.Null || !em.Exists(household) || !em.HasComponent<PropertyRenter>(household)) return false;
            if (em.HasComponent<TouristHousehold>(household) || em.HasComponent<CommuterHousehold>(household) || em.HasComponent<MovingAway>(household)) return false;
            var home = em.GetComponentData<PropertyRenter>(household).m_Property;
            if (home == Entity.Null || !em.HasComponent<Transform>(home)) return false;
            position = em.GetComponentData<Transform>(home).m_Position;
            return true;
        }

        private bool WorkplacePosition(Entity workplace, out float3 position)
        {
            var em = EntityManager;
            position = default;
            if (workplace == Entity.Null || !em.Exists(workplace)) return false;
            var building = em.HasComponent<PropertyRenter>(workplace) ? em.GetComponentData<PropertyRenter>(workplace).m_Property : workplace;
            if (building == Entity.Null || !em.HasComponent<Transform>(building)) return false;
            position = em.GetComponentData<Transform>(building).m_Position;
            return true;
        }

        private double NetWage(int level, bool cityService, EconomyParameterData economy, NativeArray<int> rates) =>
            JobChoice.NetWage(economy.GetWage(level, cityService), economy.m_ResidentialMinimumEarnings, TaxSystem.GetResidentialTaxRate(level, rates));

        private double HourlyPay(int level, bool cityService, EconomyParameterData economy)
        {
            double hours = 24 * ((economy.m_WorkDayEnd - economy.m_WorkDayStart + 1) % 1);
            return economy.GetWage(level, cityService) / Math.Max(1, hours);
        }

        // Works out the best choice for a person and, in the sweep under Apply, makes it.
        // The game's own answer, where there is one, is among the options. Null where the
        // person is not one this capability judges.
        private Option? Decide(Entity citizen, (Entity destination, float duration)? game, bool apply, EconomyParameterData economy, out bool judged, out bool waiting)
        {
            judged = false; waiting = false;
            var em = EntityManager;
            var data = em.GetComponentData<Citizen>(citizen);
            if (data.GetAge() != CitizenAge.Adult) return null;
            if (!Home(citizen, out var household, out var home)) return null;
            if (!em.HasBuffer<HouseholdCitizen>(household)) return null;
            var members = em.GetBuffer<HouseholdCitizen>(household, true);
            var rates = taxes.GetTaxRates();
            var workers = GetComponentLookup<Worker>(true);
            var citizens = GetComponentLookup<Citizen>(true);
            var health = GetComponentLookup<HealthProblem>(true);
            double income = EconomyUtils.GetHouseholdIncome(members, ref workers, ref citizens, ref health, ref economy, rates);
            bool working = em.HasComponent<Worker>(citizen);
            var worker = working ? em.GetComponentData<Worker>(citizen) : default;
            // A job outside the city is left to the game.
            if (working && (worker.m_Workplace == Entity.Null || !em.Exists(worker.m_Workplace) || em.HasComponent<Game.Objects.OutsideConnection>(worker.m_Workplace))) return null;
            // The benefit for the days left of it; someone in work would start afresh.
            double daysLeft = economy.m_UnemploymentAllowanceMaxDays - (working ? 0 : data.m_UnemploymentCounter / (double)PayWageSystem.kUpdatesPerDay);
            double notWorkingPay = JobChoice.AverageBenefit(economy.m_UnemploymentBenefit, daysLeft, JobChoice.CooldownDays);
            bool currentCityService = working && !em.HasComponent<CompanyData>(worker.m_Workplace);
            double ownNow = working ? NetWage(worker.m_Level, currentCityService, economy, rates) : notWorkingPay;
            double other = income - ownNow;
            var renting = em.GetComponentData<PropertyRenter>(household);
            var homePrefab = em.GetComponentData<PrefabRef>(renting.m_Property).m_Prefab;
            double homeCost = renting.m_Rent + costs.HomeBills(renting.m_Property, homePrefab, economy);
            double share = Mod.Settings?.CommuteValueShare ?? 0.5;
            var localWages = World.GetExistingSystemManaged<LocalWageSystem>();
            bool premiums = localWages != null && localWages.Applied;
            int education = data.GetEducationLevel();
            var homeBuilding = renting.m_Property;
            bool car = CitizenUtils.HouseholdHasCar(household, GetBufferLookup<Game.Vehicles.OwnedVehicle>(true), GetComponentLookup<Game.Vehicles.PersonalCar>(true));

            // The nearest workplaces with a job open at a level this person can take.
            var near = new List<(Vacancy v, double d)>();
            foreach (var v in vacancies)
            {
                if (working && v.Workplace == worker.m_Workplace) continue;
                if (v.Free.GetBestFor(education) < 0) continue;
                near.Add((v, math.distance(home.xz, v.Position.xz)));
            }
            near.Sort((a, b) => a.d.CompareTo(b.d));
            var considered = near.Take(NearestJobs).Select(x => x.v).ToList();
            if (game.HasValue && game.Value.destination != Entity.Null)
            {
                var g = vacancies.FirstOrDefault(v => v.Workplace == game.Value.destination);
                if (g != null && !considered.Contains(g)) considered.Add(g);
            }
            var workBuilding = working && em.HasComponent<PropertyRenter>(worker.m_Workplace) ? em.GetComponentData<PropertyRenter>(worker.m_Workplace).m_Property : worker.m_Workplace;

            // The game's own wellbeing curve, without the limits the game puts on the
            // result, and where the curve is flat a little for more spare money.
            double Score(Option o, double units)
            {
                var money = new JobOption { NetPay = o.Money.NetPay, HourlyPay = o.Money.HourlyPay, CommuteHours = JobChoice.CommuteHours(units) };
                double spare = JobChoice.Spare(money, other, homeCost, members.Length, share);
                return adapter.ConsumptionWellbeing(spare) + JobChoice.SpareTieBreak * spare;
            }
            void Timed(Option o, float units)
            {
                o.CommuteUnits = units;
                o.Money.CommuteHours = JobChoice.CommuteHours(units);
                o.Score = Score(o, units);
            }

            var options = new List<Option>();
            var notWorking = new Option { Current = !working, Money = new JobOption { NetPay = notWorkingPay } };
            notWorking.Score = Score(notWorking, 0);
            options.Add(notWorking);
            Option? current = null;
            if (working)
            {
                double payout = !currentCityService && em.HasBuffer<Employee>(worker.m_Workplace)
                    ? Payout(worker.m_Workplace, em.GetBuffer<Employee>(worker.m_Workplace, true).Length) : 0;
                double premium = premiums && localWages!.Premiums.TryGetValue(worker.m_Workplace, out var p)
                    ? LocalWage.DailyAmount(economy.GetWage(worker.m_Level), p) - economy.GetWage(worker.m_Level) : 0;
                current = new Option
                {
                    Current = true, Level = worker.m_Level, CommuteUnits = worker.m_LastCommuteTime,
                    Money = new JobOption { NetPay = ownNow + payout + premium, HourlyPay = HourlyPay(worker.m_Level, currentCityService, economy) },
                };
            }
            var candidates = new List<Option>();
            foreach (var v in considered)
            {
                int level = v.Free.GetBestFor(education);
                if (level < 0) continue;
                double premium = premiums && !v.CityService && localWages!.Premiums.TryGetValue(v.Workplace, out var p)
                    ? LocalWage.DailyAmount(economy.GetWage(level), p) - economy.GetWage(level) : 0;
                candidates.Add(new Option
                {
                    Job = v, Level = level,
                    Money = new JobOption { NetPay = NetWage(level, v.CityService, economy, rates) + premium + v.PayoutPerWorker, HourlyPay = HourlyPay(level, v.CityService, economy) },
                });
            }

            if ((Mod.Settings?.TravelSearch ?? TravelSearchMode.OnePerPerson) == TravelSearchMode.OnePerPerson)
            {
                if (!SearchPruned(homeBuilding, home, car, workBuilding, current, candidates, options, Score, Timed, working ? Reluctance : 0, out bool noRouteNow)) { waiting = true; return null; }
                if (noRouteNow) return null;
            }
            else
            {
                // By the same route search as every other job, never the commute the game
                // measured, so that the comparison is like for like. Where the search finds
                // no route to the job a person has, they are left as they are.
                if (current != null)
                {
                    if (!travel.TryGet(homeBuilding, workBuilding, car, out float trip, out bool noRouteNow)) waiting = true;
                    else if (noRouteNow) return null;
                    else { Timed(current, trip); options.Add(current); }
                }
                foreach (var c in candidates)
                {
                    if (!travel.TryGet(homeBuilding, c.Job!.Building, car, out float units, out bool noRoute)) { waiting = true; continue; }
                    if (noRoute) continue;
                    Timed(c, units);
                    options.Add(c);
                }
                // Every trip is asked for before giving up, so that they are all on their way.
                if (waiting) return null;
            }
            var scores = options.Select(o => o.Score).ToList();
            int currentIndex = options.FindIndex(o => o.Current);
            // Someone out of work gives nothing up by taking a job.
            int chosen = JobChoice.Choose(scores, currentIndex, working ? Reluctance : 0);
            judged = true;
            looked++;
            lastLooked[citizen] = simulation.frameIndex;
            var pick = options[chosen];
            if (!pick.Current && examples < 4)
            {
                examples++;
                var was = options[currentIndex];
                string Describe(Option o) => o.Job == null ? $"not working (pay {o.Money.NetPay:F0})"
                    : $"{(o.Current ? "its job" : "job")} at {GameReads.Id(o.Job?.Workplace ?? Entity.Null)} level {o.Level} (pay {o.Money.NetPay:F0}, commute {o.Money.CommuteHours:F2} h one way, costing {JobChoice.CommuteCost(o.Money, share):F0})";
                string WasText() => was.Job == null && !working ? $"not working (pay {was.Money.NetPay:F0})"
                    : $"its job at {GameReads.Id(worker.m_Workplace)} level {worker.m_Level} (pay {was.Money.NetPay:F0}, commute {was.Money.CommuteHours:F2} h one way, costing {JobChoice.CommuteCost(was.Money, share):F0})";
                Mod.Log.Info($"job-choice example: citizen={GameReads.Id(citizen)} education {education}, household of {members.Length}, other income {other:F0}, home cost {homeCost:F0}: " +
                             $"{WasText()} scores {was.Score:F2}; best {Describe(pick)} scores {pick.Score:F2}; {options.Count} options");
            }
            if (game.HasValue) return pick;
            if (pick.Current) { stayed++; return pick; }
            if (pick.Job == null)
            {
                if (!apply) { wouldQuit++; return pick; }
                Quit(citizen);
                quit++;
                return pick;
            }
            if (!apply) { wouldMove++; return pick; }
            Hire(citizen, pick, working);
            changed[citizen] = new Change { Frame = simulation.frameIndex, To = pick.Job!.Workplace };
            moved++;
            return pick;
        }

        // One search a person, in two steps. Each job's best case is its score with the
        // shortest commute its straight-line distance allows, at the highest speed limit
        // in the city. The first search times the job the person
        // has and the two jobs with the best best cases. A job whose best case cannot beat
        // the best found is never searched for; the rest are searched for together, only
        // as far as the longest commute at which any of them could still win, and that
        // search times the first one's places again, so that the choice compares times of
        // one moment. Timed options are added to the list. False while an answer is awaited.
        private const int FirstLook = 2;
        private long prunedPeople, prunedJobs, prunedSkipped, prunedSecond, prunedTimed, prunedUnder, prunedMissed, prunedLate;
        // How much the second search's times differ from the first's for the same places,
        // and how often that changes the choice among them; forcedSecond counts second
        // searches made only for this measure.
        private long retimed, retimeBig, retimeFlip, forcedSecond;
        private double retimeChange;

        private bool SearchPruned(Entity homeBuilding, float3 home, bool car, Entity workBuilding, Option? current, List<Option> candidates, List<Option> options,
            Func<Option, double, double> score, Action<Option, float> timed, double reluctance, out bool noRouteNow)
        {
            noRouteNow = false;
            int n = candidates.Count;
            var floor = new float[n];
            var bestCase = new double[n];
            for (int i = 0; i < n; i++)
            {
                floor[i] = (float)travel.FloorUnits(math.distance(home.xz, candidates[i].Job!.Position.xz));
                bestCase[i] = score(candidates[i], floor[i]);
            }
            var order = Enumerable.Range(0, n).OrderByDescending(i => bestCase[i]).ToList();
            // Not working is always an option, so nothing that scores below it is chosen.
            double floorBar = options[0].Score;
            var first = order.Where(i => bestCase[i] > floorBar).Take(FirstLook).ToList();
            var places = first.Select(i => candidates[i].Job!.Building).ToList();
            if (current != null) places.Add(workBuilding);
            if (!travel.TryGetMany(homeBuilding, places, car, TravelTimeService.MaxUnits, out var reach)) return false;
            var timedNow = new List<int>();
            if (current != null)
            {
                // Where the search finds no route to the job a person has, they are left as they are.
                if (!reach.TryGetValue(workBuilding, out float now)) { noRouteNow = true; return true; }
                timed(current, now);
                options.Add(current);
            }
            foreach (int i in first)
                if (reach.TryGetValue(candidates[i].Job!.Building, out float u)) { timed(candidates[i], u); options.Add(candidates[i]); timedNow.Add(i); }

            // The score to beat now, and the jobs that could still beat it.
            double bar = JobChoice.Threshold(options.Select(o => o.Score).ToList(), options.FindIndex(o => o.Current), reluctance);
            var rest = new List<int>();
            double within = 0;
            foreach (int i in order)
            {
                if (first.Contains(i) || !(bestCase[i] > bar)) continue;
                var c = candidates[i];
                double breakEven = JobChoice.BreakEven(u => score(c, u), bar, floor[i], TravelTimeService.MaxUnits);
                if (double.IsNaN(breakEven)) continue;
                rest.Add(i);
                within = Math.Max(within, breakEven);
            }
            bool forced = rest.Count == 0 && places.Count > 0 && (Mod.Settings?.TravelAlwaysSecondSearch ?? false);
            if (rest.Count > 0 || forced)
            {
                // For measuring: the first search's times and the choice they give.
                int firstCount = options.Count, currentAt = options.FindIndex(o => o.Current);
                var firstUnits = options.Select(o => o.CommuteUnits).ToList();
                int firstChoice = JobChoice.Choose(options.Select(o => o.Score).ToList(), currentAt, reluctance);
                // The second search times the first one's places again with the rest, so
                // that every time compared comes from the same moment's traffic. It spreads
                // as far as any of the rest could still win, and a quarter further than
                // the first search's furthest place.
                double furthest = Math.Max(current?.CommuteUnits ?? 0, timedNow.Select(i => (double)candidates[i].CommuteUnits).DefaultIfEmpty(0).Max());
                float spread = (float)Math.Min(TravelTimeService.MaxUnits, Math.Max(within, furthest * 1.25));
                var all = new HashSet<Entity>(places);
                foreach (int i in rest) all.Add(candidates[i].Job!.Building);
                if (!travel.TryGetTogether(homeBuilding, all, car, spread, out var together)) return false;
                if (current != null) { if (together.TryGetValue(workBuilding, out float u)) timed(current, u); else prunedMissed++; }
                foreach (int i in timedNow.ToList()) { if (together.TryGetValue(candidates[i].Job!.Building, out float u)) timed(candidates[i], u); else prunedMissed++; }
                for (int k = 1; k < firstCount; k++)
                {
                    if (!(firstUnits[k] > 0)) continue;
                    double change = Math.Abs(options[k].CommuteUnits - firstUnits[k]) / firstUnits[k];
                    retimed++;
                    retimeChange += change;
                    if (change > 0.1) retimeBig++;
                }
                if (JobChoice.Choose(options.Take(firstCount).Select(o => o.Score).ToList(), currentAt, reluctance) != firstChoice) retimeFlip++;
                if (forced) forcedSecond++;
                foreach (int i in rest)
                    if (together.TryGetValue(candidates[i].Job!.Building, out float u)) { timed(candidates[i], u); options.Add(candidates[i]); timedNow.Add(i); }
                // Where the bar fell with the new times, a job left out might have won.
                double after = JobChoice.Threshold(options.Select(o => o.Score).ToList(), options.FindIndex(o => o.Current), reluctance);
                foreach (int i in order) if (!first.Contains(i) && !rest.Contains(i) && bestCase[i] > after) prunedLate++;
            }
            prunedPeople++;
            prunedJobs += n;
            prunedSkipped += n - first.Count - rest.Count;
            if (rest.Count > 0) prunedSecond++;
            prunedTimed += timedNow.Count;
            // How often the best case was not a best case after all.
            foreach (int i in timedNow) if (candidates[i].CommuteUnits < floor[i] * 0.999f) prunedUnder++;
            return true;
        }

        private void Quit(Entity citizen)
        {
            var em = EntityManager;
            if (em.HasComponent<TravelPurpose>(citizen))
            {
                var purpose = em.GetComponentData<TravelPurpose>(citizen).m_Purpose;
                if (purpose == Game.Citizens.Purpose.GoingToWork || purpose == Game.Citizens.Purpose.Working) em.RemoveComponent<TravelPurpose>(citizen);
            }
            em.RemoveComponent<Worker>(citizen);
        }

        // As the game hires: the worker joins the workplace's staff at the best level
        // open to them, on a shift drawn the game's way.
        private void Hire(Entity citizen, Option pick, bool working)
        {
            var em = EntityManager;
            var v = pick.Job!;
            if (!em.Exists(v.Workplace) || !em.HasBuffer<Employee>(v.Workplace)) return;
            if (working) Quit(citizen);
            em.GetBuffer<Employee>(v.Workplace).Add(new Employee { m_Worker = citizen, m_Level = (byte)pick.Level });
            var shift = Workshift.Day;
            if (em.HasComponent<WorkplaceData>(v.Prefab))
            {
                var wd = em.GetComponentData<WorkplaceData>(v.Prefab);
                var data = em.GetComponentData<Citizen>(citizen);
                float r = new Unity.Mathematics.Random(1 + (simulation.frameIndex ^ data.m_PseudoRandom)).NextFloat();
                if (r < wd.m_EveningShiftProbability) shift = Workshift.Evening;
                else if (r < wd.m_EveningShiftProbability + wd.m_NightShiftProbability) shift = Workshift.Night;
            }
            em.AddComponentData(citizen, new Worker { m_Workplace = v.Workplace, m_Level = (byte)pick.Level, m_LastCommuteTime = pick.CommuteUnits, m_Shift = shift });
            // One job fewer open there until the game counts again.
            switch (pick.Level)
            {
                case 0: if (v.Free.m_Uneducated > 0) v.Free.m_Uneducated--; break;
                case 1: if (v.Free.m_PoorlyEducated > 0) v.Free.m_PoorlyEducated--; break;
                case 2: if (v.Free.m_Educated > 0) v.Free.m_Educated--; break;
                case 3: if (v.Free.m_WellEducated > 0) v.Free.m_WellEducated--; break;
                default: if (v.Free.m_HighlyEducated > 0) v.Free.m_HighlyEducated--; break;
            }
            if (em.HasComponent<FreeWorkplaces>(v.Workplace)) em.SetComponentData(v.Workplace, v.Free);
        }
    }

    // Judges the game's job search answers just before the game acts on them.
    public partial class JobChoiceGate : GameSystemBase
    {
        private JobChoiceSystem capability = null!;
        private bool stopped;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;
        protected override void OnCreate()
        {
            base.OnCreate();
            capability = World.GetOrCreateSystemManaged<JobChoiceSystem>();
        }
        protected override void OnUpdate()
        {
            if (stopped) return;
            long started = Timing.Start();
            try { capability.JudgeSearch(); }
            catch (Exception error)
            {
                // Like a fault in a capability: stop for the session and say so once.
                stopped = true;
                Mod.Log.Error(error, "job-choice stopped judging the game's job search for this session; the game's search decides");
            }
            finally { Timing.Stop("job-choice search", started); }
        }
    }
}
