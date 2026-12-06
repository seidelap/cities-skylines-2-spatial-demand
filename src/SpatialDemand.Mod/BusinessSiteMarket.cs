using System;
using System.Collections.Generic;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Common;
using Game.Companies;
using Game.Economy;
using Game.Prefabs;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using Transform = Game.Objects.Transform;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // Shared read-only service: companies looking for premises, premises free now, and
    // premises under construction, with a quote for any company at any of them. It never
    // writes to the game.
    public partial class BusinessSiteMarket : GameSystemBase
    {
        public sealed class Seeker
        {
            public Entity Company, Prefab;
            public IndustrialProcessData Process;
            public bool Commercial;
        }

        public sealed class Site
        {
            public Entity Building, Prefab, Edge;
            public BuildingPropertyData Property;
            public float X, Z, Curve;
            public double Rent;
            public bool UnderConstruction;
            public BusinessBook.Place Place => new BusinessBook.Place { X = X, Z = Z, Rent = Rent, BuildingPrefab = Prefab, Edge = Edge, CurvePos = Curve, Building = Building };
        }

        public sealed class View
        {
            public readonly List<Seeker> Seekers = new List<Seeker>();
            public readonly List<Site> Free = new List<Site>();
            public readonly List<Site> Building = new List<Site>();
            public IReadOnlyDictionary<(Entity edge, SiteUse use), SiteRecord> Sites = new Dictionary<(Entity, SiteUse), SiteRecord>();
            public float Radius;
            // Each seeker's best margin at premises free now or being built.
            public readonly Dictionary<Seeker, double> BestOther = new Dictionary<Seeker, double>();
            // Business types company entry could bring in, worked out once per view.
            public List<Seeker>? Entrants;
            // Free premises in signature buildings. The mod does not place companies
            // there, so a company one of them would suit is left to the game's search.
            public readonly List<BuildingPropertyData> FreeSignature = new List<BuildingPropertyData>();
        }

        private EntityQuery seekers, premisesFree, premisesBuilding, premisesSignature, templates, seekingIndustry, warehouses;
        // The game's search for industrial premises looks at every company without
        // premises, whether or not its own search is switched on; its search for shops
        // looks only at those whose search is on. While a capability submits rent
        // requests or keeps companies waiting, the industrial search is given a query
        // like the shops' one, so that a company the mod has just placed, or is
        // keeping out, is not placed a second time by the game in the same frame. The
        // game's own company update switches a waiting company's search back on, as it
        // does for shops.
        private System.Reflection.FieldInfo? industryQueryField;
        private Game.Simulation.IndustrialFindPropertySystem industrialSearch = null!;
        private Game.Simulation.SimulationSystem simulationSystem = null!;
        private EntityQuery originalIndustryQuery;
        private bool industrySwapped;
        private readonly HashSet<string> industryUsers = new HashSet<string>();
        private uint lastWarehouseSweep;

        // Companies that business sites has turned away and is keeping out of the game's
        // search. Their own search is off, so the game's query no longer shows them.
        internal readonly Dictionary<Entity, Seeker> Held = new Dictionary<Entity, Seeker>();
        private BusinessBook book = null!;
        private SiteRecordsSystem siteRecords = null!;

        public BusinessBook Book => book;

        protected override void OnCreate()
        {
            base.OnCreate();
            book = World.GetOrCreateSystemManaged<BusinessBook>();
            siteRecords = World.GetOrCreateSystemManaged<SiteRecordsSystem>();
            seekers = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadOnly<PropertySeeker>(), ComponentType.ReadOnly<PrefabRef>() },
                // Warehouses and extractors are left to the game: it places extractors by
                // what the deposit under them holds, which is not judged here.
                None = new[]
                {
                    ComponentType.ReadOnly<Game.Companies.StorageCompany>(), ComponentType.ReadOnly<Game.Companies.ExtractorCompany>(),
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Created>(),
                },
            });
            // Only buildings with premises on the market or still being built are read:
            // a city has few of those among all its company buildings.
            EntityQueryDesc Premises(ComponentType state) => new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<Renter>(), state },
                Any = new[] { ComponentType.ReadOnly<CommercialProperty>(), ComponentType.ReadOnly<IndustrialProperty>(), ComponentType.ReadOnly<OfficeProperty>() },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(),
                    ComponentType.ReadOnly<Condemned>(), ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Signature>(),
                    ComponentType.ReadOnly<Game.Buildings.ExtractorProperty>(),
                },
            };
            premisesSignature = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Renter>(), ComponentType.ReadOnly<PropertyOnMarket>(), ComponentType.ReadOnly<Signature>() },
                Any = new[] { ComponentType.ReadOnly<CommercialProperty>(), ComponentType.ReadOnly<IndustrialProperty>(), ComponentType.ReadOnly<OfficeProperty>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>(), ComponentType.ReadOnly<Destroyed>() },
            });
            industrialSearch = World.GetOrCreateSystemManaged<Game.Simulation.IndustrialFindPropertySystem>();
            simulationSystem = World.GetOrCreateSystemManaged<Game.Simulation.SimulationSystem>();
            industryQueryField = typeof(Game.Simulation.IndustrialFindPropertySystem).GetField("m_IndustryQuery", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            // The game's own query with one more condition: the company's search is on.
            seekingIndustry = GetEntityQuery(ComponentType.ReadWrite<Game.Companies.IndustrialCompany>(), ComponentType.ReadWrite<CompanyData>(),
                ComponentType.ReadWrite<PropertySeeker>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<ServiceAvailable>(),
                ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Temp>(), ComponentType.Exclude<Created>(), ComponentType.Exclude<Game.Companies.ExtractorCompany>());
            warehouses = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Companies.StorageCompany>(), ComponentType.ReadOnly<CompanyData>(), ComponentType.ReadWrite<PropertySeeker>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Created>() },
                Options = EntityQueryOptions.IgnoreComponentEnabledState,
            });
            premisesFree = GetEntityQuery(Premises(ComponentType.ReadOnly<PropertyOnMarket>()));
            premisesBuilding = GetEntityQuery(Premises(ComponentType.ReadOnly<UnderConstruction>()));
            templates = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ArchetypeData>(), ComponentType.ReadOnly<IndustrialProcessData>() },
                Any = new[] { ComponentType.ReadOnly<CommercialCompanyData>(), ComponentType.ReadOnly<IndustrialCompanyData>() },
                None = new[] { ComponentType.ReadOnly<StorageCompanyData>(), ComponentType.ReadOnly<ExtractorCompanyData>() },
            });
            Enabled = false;
        }

        protected override void OnUpdate() { }

        // What was free belongs to the city it was read in.
        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            System.Array.Clear(noneFree, 0, noneFree.Length);
        }

        protected override void OnDestroy()
        {
            RestoreIndustrySearch();
            base.OnDestroy();
        }

        // Called at every update by a capability that submits rent requests: wanted
        // while it is applied or still awaits a receipt.
        internal void SkipIdleIndustry(string user, bool wanted)
        {
            if (wanted) industryUsers.Add(user); else industryUsers.Remove(user);
            if (industryUsers.Count == 0) { RestoreIndustrySearch(); return; }
            if (!industrySwapped)
            {
                if (industryQueryField == null)
                    throw new InvalidOperationException("IndustrialFindPropertySystem.m_IndustryQuery not found in this game version; the game's industrial search cannot be kept from placing companies the mod has placed");
                originalIndustryQuery = (EntityQuery)industryQueryField.GetValue(industrialSearch);
                industryQueryField.SetValue(industrialSearch, seekingIndustry);
                industrySwapped = true;
                Mod.Log.Info("the game's search for industrial premises now skips companies whose own search is off, as its search for shops does");
            }
            // Nothing in the game switches a warehouse company's search back on, and
            // the mod never places or holds one: any left without premises and with
            // its search off is switched on again, as the game's own query would have
            // gone on looking at it.
            uint frame = simulationSystem.frameIndex;
            if (unchecked(frame - lastWarehouseSweep) < 256) return;
            lastWarehouseSweep = frame;
            var em = EntityManager;
            using var entities = warehouses.ToEntityArray(Allocator.Temp);
            foreach (var company in entities)
            {
                if (em.IsComponentEnabled<PropertySeeker>(company)) continue;
                if (em.HasComponent<PropertyRenter>(company) && em.GetComponentData<PropertyRenter>(company).m_Property != Entity.Null) continue;
                em.SetComponentEnabled<PropertySeeker>(company, true);
            }
        }

        internal void RestoreIndustrySearch()
        {
            industryUsers.Clear();
            if (!industrySwapped || industryQueryField == null) return;
            industryQueryField.SetValue(industrialSearch, originalIndustryQuery);
            industrySwapped = false;
            Mod.Log.Info("the game's search for industrial premises handed back as it was");
        }

        // The business types site-led company entry chooses from.
        public List<Seeker> Entrants(View view)
        {
            if (view.Entrants != null) return view.Entrants;
            var em = EntityManager;
            var list = new List<Seeker>();
            using (var types = templates.ToEntityArray(Allocator.Temp))
                foreach (var template in types)
                    list.Add(new Seeker
                    {
                        Company = Entity.Null, Prefab = template,
                        Process = em.GetComponentData<IndustrialProcessData>(template),
                        Commercial = em.HasComponent<CommercialCompanyData>(template),
                    });
            view.Entrants = list;
            return list;
        }

        // Read without waiting for the game's jobs, to tell whether anything has
        // changed since a pass that found nothing to do: how many buildings have
        // premises on the market or being built, and which companies are looking.
        public int PremisesOpen => premisesFree.CalculateEntityCountWithoutFiltering() + premisesBuilding.CalculateEntityCountWithoutFiltering();

        // Premises a company could take now, counted after waiting only for the jobs
        // that write tenant lists, which is far less than all of them. Premises still
        // being built are not counted: nobody can be placed in them yet. With a
        // sector given, only premises of that sector's kind, told by what kind of
        // property the building is; reading its details would wait for more jobs.
        public int FreePremisesNow(bool? commercial = null)
        {
            // Where none were free, and no building has come onto or gone off the
            // market since, the answer is taken as still none for up to 256 frames
            // instead of waiting for the game's jobs to ask again: in a city of
            // 200,000 asking at every pass was the largest part of the mod's time.
            int key = commercial == null ? 0 : commercial.Value ? 1 : 2;
            int onMarket = premisesFree.CalculateEntityCountWithoutFiltering();
            uint frame = simulationSystem.frameIndex;
            if (noneFree[key] && onMarket == noneFreeCount[key] && unchecked(frame - noneFreeFrame[key]) < 256) return 0;
            int answer = CountFreePremises(commercial);
            noneFree[key] = answer == 0; noneFreeCount[key] = onMarket; noneFreeFrame[key] = frame;
            return answer;
        }

        private readonly bool[] noneFree = new bool[3];
        private readonly int[] noneFreeCount = new int[3];
        private readonly uint[] noneFreeFrame = new uint[3];

        private int CountFreePremises(bool? commercial)
        {
            var em = EntityManager;
            em.CompleteDependencyBeforeRO<Renter>();
            int free = 0;
            using var entities = premisesFree.ToEntityArray(Allocator.Temp);
            foreach (var b in entities)
            {
                if (em.HasComponent<UnderConstruction>(b)) continue;
                if (commercial.HasValue &&
                    !(commercial.Value ? em.HasComponent<CommercialProperty>(b)
                                       : em.HasComponent<IndustrialProperty>(b) || em.HasComponent<OfficeProperty>(b))) continue;
                bool taken = false;
                foreach (var r in em.GetBuffer<Renter>(b, true))
                    if (em.HasComponent<CompanyData>(r.m_Renter)) { taken = true; break; }
                if (!taken) free++;
            }
            return free;
        }

        // Which companies of a sector are looking, as one number that changes when
        // they do, and how many there are.
        public ulong SeekersKey(bool commercial, out int count)
        {
            var em = EntityManager;
            using var entities = seekers.ToEntityArray(Allocator.Temp);
            ulong key = 1469598103934665603UL;
            count = 0;
            foreach (var e in entities)
            {
                if (em.HasComponent<ServiceAvailable>(e) != commercial) continue;
                count++;
                key = unchecked(key * 1099511628211UL ^ (uint)e.Index ^ ((ulong)(uint)e.Version << 32));
            }
            return key;
        }

        public bool HoldsAny(bool commercial)
        {
            foreach (var held in Held.Values) if (held.Commercial == commercial) return true;
            return false;
        }

        // Reads seekers, premises, company records and site records. Call after completing
        // jobs. Company and site records are read again every 256 frames in a small
        // city and less often in a large one (see BusinessBook.RefreshInterval).
        public View Build(uint frame, float radius, EconomyParameterData economy)
        {
            var em = EntityManager;
            if (unchecked(frame - book.RefreshedFrame) >= book.RefreshInterval || book.RefreshedFrame == 0)
            {
                long started = Timing.Start();
                book.Refresh(frame);
                Timing.Stop(Timing.Book + "reading companies", started);
                started = Timing.Start();
                siteRecords.Refresh();
                Timing.Stop(Timing.Book + "reading sites", started);
            }
            var view = new View { Sites = siteRecords.Records, Radius = radius };
            using (var entities = seekers.ToEntityArray(Allocator.Temp))
                foreach (var company in entities)
                {
                    if (em.HasComponent<PropertyRenter>(company) && em.GetComponentData<PropertyRenter>(company).m_Property != Entity.Null) continue;
                    var prefab = em.GetComponentData<PrefabRef>(company).m_Prefab;
                    if (!em.HasComponent<IndustrialProcessData>(prefab)) continue;
                    view.Seekers.Add(new Seeker
                    {
                        Company = company, Prefab = prefab, Process = em.GetComponentData<IndustrialProcessData>(prefab),
                        Commercial = em.HasComponent<ServiceAvailable>(company),
                    });
                }
            if (Held.Count > 0)
            {
                var seeking = new HashSet<Entity>();
                foreach (var s in view.Seekers) seeking.Add(s.Company);
                foreach (var held in new List<Entity>(Held.Keys))
                {
                    bool exists = em.Exists(held) && !em.HasComponent<Deleted>(held);
                    bool waiting = exists && !(em.HasComponent<PropertyRenter>(held) && em.GetComponentData<PropertyRenter>(held).m_Property != Entity.Null);
                    if (!waiting) Held.Remove(held);
                    else if (!seeking.Contains(held)) view.Seekers.Add(Held[held]);
                }
            }
            using (var entities = premisesSignature.ToEntityArray(Allocator.Temp))
                foreach (var b in entities)
                {
                    var prefab = em.GetComponentData<PrefabRef>(b).m_Prefab;
                    if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                    bool taken = false;
                    foreach (var r in em.GetBuffer<Renter>(b, true))
                        if (em.HasComponent<CompanyData>(r.m_Renter)) { taken = true; break; }
                    if (!taken) view.FreeSignature.Add(em.GetComponentData<BuildingPropertyData>(prefab));
                }
            for (int pass = 0; pass < 2; pass++)
            using (var entities = (pass == 0 ? premisesBuilding : premisesFree).ToEntityArray(Allocator.Temp))
                foreach (var b in entities)
                {
                    bool building = em.HasComponent<UnderConstruction>(b);
                    // A building being rebuilt while on the market was read in the first pass.
                    if (building && pass == 1) continue;
                    var prefab = em.GetComponentData<PrefabRef>(b).m_Prefab;
                    if (building)
                    {
                        var next = em.GetComponentData<UnderConstruction>(b).m_NewPrefab;
                        if (next != Entity.Null) prefab = next;
                    }
                    if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                    bool taken = false;
                    foreach (var r in em.GetBuffer<Renter>(b, true))
                        if (em.HasComponent<CompanyData>(r.m_Renter)) { taken = true; break; }
                    if (taken) continue;
                    var data = em.GetComponentData<Building>(b);
                    var pos = em.GetComponentData<Transform>(b).m_Position;
                    var site = new Site
                    {
                        Building = b, Prefab = prefab, Edge = data.m_RoadEdge, Property = em.GetComponentData<BuildingPropertyData>(prefab),
                        X = pos.x, Z = pos.z, Curve = data.m_CurvePosition, UnderConstruction = building,
                        Rent = building ? GameReads.RentPerUnit(em, prefab, GameReads.LandValueOf(em, data.m_RoadEdge), economy)
                                        : em.GetComponentData<PropertyOnMarket>(b).m_AskingRent,
                    };
                    (building ? view.Building : view.Free).Add(site);
                }
            return view;
        }

        // Premises just let through, added to a view already read as premises being
        // built, so that the next proposal counts them as competition without the
        // market being read again. They have no building yet.
        public void AddApproved(View view, BusinessBook.Place place, BuildingPropertyData property, EconomyParameterData economy)
        {
            view.Building.Add(new Site
            {
                Building = Entity.Null, Prefab = place.BuildingPrefab, Edge = place.Edge, Property = property,
                X = place.X, Z = place.Z, Curve = place.CurvePos, UnderConstruction = true,
                Rent = GameReads.RentPerUnit(EntityManager, place.BuildingPrefab, GameReads.LandValueOf(EntityManager, place.Edge), economy),
            });
            // What each seeker could do elsewhere now includes these premises.
            view.BestOther.Clear();
        }

        // The game's own compatibility rule between a company and premises.
        public static bool Allows(BuildingPropertyData property, Seeker seeker)
        {
            var output = seeker.Process.m_Output.m_Resource;
            var input = seeker.Process.m_Input1.m_Resource | seeker.Process.m_Input2.m_Resource;
            var allowed = seeker.Commercial ? property.m_AllowedSold : property.m_AllowedManufactured;
            return (output & allowed) != Resource.NoResource && (input & property.m_AllowedInput) == input;
        }

        public bool TryQuote(View view, Seeker seeker, BusinessBook.Place place, out BusinessBook.Explained quote, bool? staffing = null, bool? ledger = null) =>
            book.TryQuote(seeker.Prefab, seeker.Process, seeker.Commercial, place, view.Radius, view.Sites, out quote, staffing, ledger);

        // The best a seeker could do at premises free now or being built, other than the
        // one excluded, in whatever its decisions go by: money left after rent, or the
        // advantage over its kind's usual margin. Negative infinity if none fits.
        public double BestOtherMargin(View view, Seeker seeker, Entity exclude)
        {
            if (exclude == Entity.Null && view.BestOther.TryGetValue(seeker, out var known)) return known;
            double best = double.NegativeInfinity;
            foreach (var list in new[] { view.Free, view.Building })
                foreach (var site in list)
                {
                    if ((exclude != Entity.Null && site.Building == exclude) || !Allows(site.Property, seeker)) continue;
                    if (TryQuote(view, seeker, site.Place, out var q)) best = Math.Max(best, q.Decision);
                }
            if (exclude == Entity.Null) view.BestOther[seeker] = best;
            return best;
        }

        // Premises on a full street as something to bid for: the street and use, the
        // place and kind of a building that stands for them, and the rent of a unit
        // like that there now.
        public struct StreetTarget
        {
            public Entity Street;
            public int Use;
            public BusinessBook.Place Place;
            public BuildingPropertyData Property;
            public double Rent;
        }

        // Bids for premises on full streets, from companies that are looking for
        // premises now. Each bids for one street at most: the one where it would have
        // most left after the rent there now, and only if that beats what it could
        // keep at the best premises free or being built. Its bid is what it would
        // have left before rent, less what it could keep at that other place. For each
        // street and use with a bid, every bid as a multiple of the rent there now,
        // highest first. Types of company that are not looking do not bid.
        public Dictionary<(Entity, int), List<double>> StreetBids(View view, IReadOnlyList<StreetTarget> targets, out int bidders)
        {
            var result = new Dictionary<(Entity, int), List<double>>();
            bidders = 0;
            foreach (var seeker in view.Seekers)
            {
                int best = -1;
                double bestLeft = double.NegativeInfinity, bestGross = 0;
                for (int t = 0; t < targets.Count; t++)
                {
                    if (!Allows(targets[t].Property, seeker)) continue;
                    var place = targets[t].Place;
                    place.Rent = 0;
                    if (!TryQuote(view, seeker, place, out var q)) continue;
                    double gross = q.Basis.HasValue ? q.Quote.Gross : q.GrossAdvantage;
                    if (gross - targets[t].Rent > bestLeft) { bestLeft = gross - targets[t].Rent; best = t; bestGross = gross; }
                }
                if (best < 0) continue;
                double bid = bestGross - Math.Max(0, BestOtherMargin(view, seeker, Entity.Null));
                double rent = Math.Max(1, targets[best].Rent);
                if (!(bid > rent)) continue;
                var key = (targets[best].Street, targets[best].Use);
                if (!result.TryGetValue(key, out var list)) result[key] = list = new List<double>();
                list.Add(bid / rent);
                bidders++;
            }
            foreach (var list in result.Values) list.Sort((a, b) => b.CompareTo(a));
            return result;
        }

        // The highest rent at which some seeking company would take premises of this kind
        // at this position and do better than its kind does now. Null if none would.
        public double? FillPrice(View view, BusinessBook.Place place, BuildingPropertyData property, Entity exclude, out int bidders)
        {
            place.Rent = 0;
            var bids = new List<(double, double)>();
            // Where the quote follows the game's accounts, a bid is what the business
            // would have left before rent, less what it could keep at its best other
            // site. Otherwise it is the rent that leaves it as well off as its kind is
            // now; that measure rises as rents rise, which let market land value ratchet
            // rents up until companies failed, so it is only used where money is not known.
            static (double, double) Bid(BusinessBook.Explained q, double other) =>
                q.Basis.HasValue ? (q.Quote.Gross, other) : (q.GrossAdvantage, other);
            foreach (var seeker in view.Seekers)
            {
                if (!Allows(property, seeker) || !TryQuote(view, seeker, place, out var q)) continue;
                bids.Add(Bid(q, BestOtherMargin(view, seeker, exclude)));
            }
            // While company entry is applied, a vacant premise also draws the types the
            // city already has, whether or not one is seeking now. Without this nothing
            // would be built for a type the game has no citywide demand for, and entry
            // would have no premise to fill.
            if ((Mod.Settings?.CompanyEntry ?? CapabilityMode.Off) == CapabilityMode.Apply)
                foreach (var entrant in Entrants(view))
                {
                    if (!Allows(property, entrant) || !TryQuote(view, entrant, place, out var q)) continue;
                    if (q.ProfileSource != "same type" && q.ProfileSource != "same product") continue;
                    bids.Add(Bid(q, 0));
                }
            bidders = bids.Count;
            return SiteMatching.FillPrice(bids);
        }
    }
}
