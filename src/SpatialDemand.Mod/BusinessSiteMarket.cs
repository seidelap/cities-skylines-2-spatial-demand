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
        }

        private EntityQuery seekers, premises, templates;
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
            premises = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Transform>(), ComponentType.ReadOnly<Renter>() },
                Any = new[] { ComponentType.ReadOnly<CommercialProperty>(), ComponentType.ReadOnly<IndustrialProperty>(), ComponentType.ReadOnly<OfficeProperty>() },
                None = new[]
                {
                    ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(),
                    ComponentType.ReadOnly<Condemned>(), ComponentType.ReadOnly<Destroyed>(), ComponentType.ReadOnly<Signature>(),
                    ComponentType.ReadOnly<Game.Buildings.ExtractorProperty>(),
                },
            });
            templates = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<ArchetypeData>(), ComponentType.ReadOnly<IndustrialProcessData>() },
                Any = new[] { ComponentType.ReadOnly<CommercialCompanyData>(), ComponentType.ReadOnly<IndustrialCompanyData>() },
                None = new[] { ComponentType.ReadOnly<StorageCompanyData>(), ComponentType.ReadOnly<ExtractorCompanyData>() },
            });
            Enabled = false;
        }

        protected override void OnUpdate() { }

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

        public bool HasSeekers => !seekers.IsEmpty;

        // Reads seekers, premises, company records and site records. Call after completing
        // jobs. Company and site records are refreshed at most every 256 frames.
        public View Build(uint frame, float radius, EconomyParameterData economy)
        {
            var em = EntityManager;
            if (unchecked(frame - book.RefreshedFrame) >= 256 || book.RefreshedFrame == 0)
            {
                book.Refresh(frame);
                siteRecords.Refresh();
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
            foreach (var held in new List<Entity>(Held.Keys))
            {
                bool exists = em.Exists(held) && !em.HasComponent<Deleted>(held);
                bool waiting = exists && !(em.HasComponent<PropertyRenter>(held) && em.GetComponentData<PropertyRenter>(held).m_Property != Entity.Null);
                if (!waiting) Held.Remove(held);
                else if (!view.Seekers.Exists(s => s.Company == held)) view.Seekers.Add(Held[held]);
            }
            using (var entities = premises.ToEntityArray(Allocator.Temp))
                foreach (var b in entities)
                {
                    bool building = em.HasComponent<UnderConstruction>(b);
                    var prefab = em.GetComponentData<PrefabRef>(b).m_Prefab;
                    if (building)
                    {
                        var next = em.GetComponentData<UnderConstruction>(b).m_NewPrefab;
                        if (next != Entity.Null) prefab = next;
                    }
                    else if (!em.HasComponent<PropertyOnMarket>(b)) continue;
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
                    if (site.Building == exclude || !Allows(site.Property, seeker)) continue;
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
