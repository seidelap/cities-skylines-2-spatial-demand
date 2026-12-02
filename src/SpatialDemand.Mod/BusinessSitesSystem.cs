using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Agents;
using Game.Buildings;
using Game.Prefabs;
using Game.Simulation;
using SpatialDemand.Core;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Capability: business type by site. For companies looking for premises, find the
    // best positive-margin site, where margin is sales near the site less delivered
    // inputs, wages and the site's rent. A site ends up with whichever seeking type earns
    // most there. Companies with no positive margin anywhere are left to the game.
    //
    // Where quotes follow the game's accounts, the margin is the money the company would
    // really have left. A company with no site that leaves it any is then turned away
    // while market land value is applied: its own search is switched off before the
    // game's search can place it at a loss. The game removes a company that has no
    // premises and is not searching, and creates another of that product later while it
    // still sees demand for it; that one is placed once rents have fallen far enough for
    // a site to pay. A company the game does not remove is kept out of its search at
    // every pass.
    //
    // It runs just before the game's own property search for each sector. Observe logs
    // the choice and later what the game chose. Apply submits the same rent request the
    // game's search submits and turns that company's search off; Maintain checks the
    // receipt and turns the search back on if the request was refused.
    public partial class BusinessSitesSystem : CapabilitySystem
    {
        private struct Pending { public Entity Site; public uint Frame; public bool Applied; public double Margin; }

        private BusinessSiteMarket market = null!;
        private PredictionCheckSystem check = null!;
        private PropertyProcessingSystem processing = null!;
        private SimulationSystem simulation = null!;
        private readonly Dictionary<Entity, Pending> pending = new Dictionary<Entity, Pending>();
        private long proposed, submitted, settled, recovered, agreed, differed, unplacedByGame, heldEver;
        // Since the last summary: companies turned away by product, and the nearest any came to paying.
        private readonly Dictionary<Game.Economy.Resource, int> turnedAway = new Dictionary<Game.Economy.Resource, int>();
        private string nearest = "";
        private double nearestLeft = double.NegativeInfinity;
        private uint lastSummary, lastNoneCommercial, lastNoneIndustrial;
        private bool industrialStopped;

        protected override string CapabilityName => "business-sites";
        protected override CapabilityMode RequestedMode => Mod.Settings?.BusinessSites ?? CapabilityMode.Off;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            market = World.GetOrCreateSystemManaged<BusinessSiteMarket>();
            check = World.GetOrCreateSystemManaged<PredictionCheckSystem>();
            processing = World.GetOrCreateSystemManaged<PropertyProcessingSystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
        }

        // Nothing to undo: the game's own search takes over. Pending receipts are still
        // checked by Maintain.
        public override void Release() { ReleaseHeld("the capability left Apply"); }
        protected override void ForgetCity() { pending.Clear(); market.Held.Clear(); turnedAway.Clear(); nearest = ""; nearestLeft = double.NegativeInfinity; }

        // Waiting only makes sense while rents can fall to meet the company.
        private static bool HoldWanted =>
            BusinessBook.ByProfit && (Mod.Settings?.MarketLandValue ?? CapabilityMode.Off) == CapabilityMode.Apply;

        private void ReleaseHeld(string why)
        {
            if (market.Held.Count == 0) return;
            var em = EntityManager;
            foreach (var company in market.Held.Keys)
                if (em.Exists(company) && em.HasComponent<PropertySeeker>(company)) em.SetComponentEnabled<PropertySeeker>(company, true);
            Mod.Log.Info($"business-sites handed {market.Held.Count} companies it was keeping out of the game's search back to it: {why}");
            market.Held.Clear();
        }

        public override void Maintain()
        {
            if (market.Held.Count > 0 && !(Mode == CapabilityMode.Apply && HoldWanted))
                ReleaseHeld("turning away needs business sites, quotes by the game's accounts and market land value all applied");
            if (pending.Count == 0) return;
            var em = EntityManager;
            uint frame = simulation.frameIndex;
            foreach (var entry in pending.ToList())
            {
                var company = entry.Key;
                var p = entry.Value;
                if (frame == p.Frame) continue;
                bool exists = em.Exists(company);
                var property = exists && em.HasComponent<PropertyRenter>(company) ? em.GetComponentData<PropertyRenter>(company).m_Property : Entity.Null;
                if (p.Applied)
                {
                    if (property == p.Site) { settled++; pending.Remove(company); continue; }
                    if (exists && property == Entity.Null && em.HasComponent<PropertySeeker>(company) && unchecked(frame - p.Frame) >= 16)
                    {
                        // Refused or lost: hand the company back to the game's search.
                        em.SetComponentEnabled<PropertySeeker>(company, true);
                        recovered++;
                        Mod.Log.Info($"business-sites receipt company={GameReads.Id(company)} site={GameReads.Id(p.Site)} result=refused, search handed back to the game");
                        pending.Remove(company);
                    }
                    else if (!exists || unchecked(frame - p.Frame) > 4096) pending.Remove(company);
                    continue;
                }
                // Observe: compare with where the game put the company.
                if (property != Entity.Null)
                {
                    if (property == p.Site) agreed++; else differed++;
                    pending.Remove(company);
                }
                else if (!exists || unchecked(frame - p.Frame) > 16384) { unplacedByGame++; pending.Remove(company); }
            }
        }

        public override void Run(bool apply) => Pass(apply, commercial: true);

        // Called by the industrial pass system, just before the game's industrial search.
        internal void RunIndustrialPass()
        {
            if (Mode == CapabilityMode.Off || industrialStopped) return;
            try { Pass(Mode == CapabilityMode.Apply, commercial: false); }
            catch (Exception error)
            {
                // Like a fault in the capability itself: stop for the session, say so once.
                industrialStopped = true;
                Mod.Log.Error(error, "business-sites industrial pass failed and is stopped for this session; the game's search places these companies");
            }
        }

        private void Pass(bool apply, bool commercial)
        {
            if (!market.HasSeekers && market.Held.Count == 0) { Summary(); return; }
            EntityManager.CompleteAllTrackedJobs();
            var em = EntityManager;
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            uint frame = simulation.frameIndex;
            float radius = Mod.Settings?.NearbyRadiusMetres ?? 500;
            var view = market.Build(frame, radius, economy);
            var seekers = view.Seekers.Where(s => s.Commercial == commercial && !pending.ContainsKey(s.Company)).ToList();
            if (seekers.Count == 0) { Summary(); return; }
            // With no premises free there is nothing to quote, but waiting companies
            // still have to be kept out of the game's search below.
            if (view.Free.Count == 0 && !(apply && HoldWanted)) { Summary(); return; }
            var margins = new double[seekers.Count, view.Free.Count];
            var quotes = new Dictionary<(int, int), BusinessBook.Explained>();
            for (int c = 0; c < seekers.Count; c++)
                for (int s = 0; s < view.Free.Count; s++)
                {
                    margins[c, s] = double.NegativeInfinity;
                    var site = view.Free[s];
                    if (!BusinessSiteMarket.Allows(site.Property, seekers[c])) continue;
                    if (!market.TryQuote(view, seekers[c], site.Place, out var q)) continue;
                    margins[c, s] = q.Decision;
                    quotes[(c, s)] = q;
                }
            int cap = Math.Max(1, Mod.Settings?.BusinessPlacementsPerPass ?? 4);
            var placements = SiteMatching.Assign(margins, cap);
            foreach (var p in placements)
            {
                var seeker = seekers[p.Company];
                var site = view.Free[p.Site];
                var q = quotes[(p.Company, p.Site)];
                proposed++;
                Mod.Log.Info($"business-sites {(apply ? "place" : "would place")} {(commercial ? "shop" : "company")} " +
                             $"{seeker.Process.m_Output.m_Resource} company={GameReads.Id(seeker.Company)} at site={GameReads.Id(site.Building)} " +
                             (q.Basis.HasValue ? $"left after rent={q.Quote.Margin:F0} (its kind's usual {q.TypicalMargin:F0}; here: revenue {q.Quote.Revenue:F0}"
                                               : $"advantage={q.Advantage:F0} over its kind's usual margin {q.TypicalMargin:F0} (here: revenue {q.Quote.Revenue:F0}") +
                             (double.IsNaN(q.ExpectedCustomers) ? "" : $" from {q.ExpectedCustomers:F1} expected customers") +
                             $", inputs {q.Quote.InputCost:F0}, wages {q.Quote.Wages:F0}, rent {q.Quote.Rent:F0}; profile {q.ProfileSource}" +
                             (q.Staff != null ? $"; projected staff {q.Staff.Filled.Total:F1} of {q.Staff.Jobs} jobs, {q.Staff.Filled.CommuterTotal:F1} from outside" : "") +
                             (q.Basis.HasValue ? $"; by the game's accounts: {q.Basis.Value.Units:F0} units a day of {q.Basis.Value.Capacity:F0} it could do" +
                                 (q.Basis.Value.Shop ? $" at price factor {q.Basis.Value.PriceFactor:F2}" : "") +
                                 $", seller add-on {q.Basis.Value.InputAddOnPerUnit:F1} a unit, upkeep {q.Quote.Upkeep:F0}, fees {q.Quote.Fees:F0}, tax {q.Quote.Tax:F0}" : "") + ")");
                if (apply)
                {
                    var queue = processing.GetRentActionQueue(out var deps);
                    deps.Complete();
                    queue.Enqueue(new RentAction { m_Property = site.Building, m_Renter = seeker.Company });
                    em.SetComponentEnabled<PropertySeeker>(seeker.Company, false);
                    market.Held.Remove(seeker.Company);
                    submitted++;
                    check.NotePlacement(seeker.Company, site.Building, q, seeker.Process.m_Output.m_Resource, commercial, "business-sites");
                }
                pending[seeker.Company] = new Pending { Site = site.Building, Frame = frame, Applied = apply, Margin = p.Margin };
            }
            if (apply && HoldWanted)
            {
                var placed = new HashSet<int>(placements.Select(p => p.Company));
                for (int c = 0; c < seekers.Count; c++)
                {
                    var seeker = seekers[c];
                    if (placed.Contains(c) || !em.HasComponent<PropertySeeker>(seeker.Company)) continue;
                    // Any site that pays would have been taken above, unless the pass was
                    // full; either way the game's search must not place it at a loss. The
                    // game's own company update switches a waiting company's search back
                    // on, after which its search would place the company anywhere or,
                    // failing twice, delete it. So the search is switched off again at
                    // every pass, which runs just before the game's.
                    if (em.IsComponentEnabled<PropertySeeker>(seeker.Company)) em.SetComponentEnabled<PropertySeeker>(seeker.Company, false);
                    if (market.Held.ContainsKey(seeker.Company)) continue;
                    market.Held[seeker.Company] = seeker;
                    heldEver++;
                    var product = seeker.Process.m_Output.m_Resource;
                    turnedAway.TryGetValue(product, out int times); turnedAway[product] = times + 1;
                    double best = double.NegativeInfinity; int at = -1;
                    for (int s = 0; s < view.Free.Count; s++) if (margins[c, s] > best) { best = margins[c, s]; at = s; }
                    if (at >= 0 && best > nearestLeft)
                    {
                        nearestLeft = best;
                        var q = quotes[(c, at)];
                        nearest = $"{(commercial ? "shop" : "company")} {product} at site={GameReads.Id(view.Free[at].Building)} would have {best:F0} left " +
                                  $"(revenue {q.Quote.Revenue:F0}, inputs {q.Quote.InputCost:F0}, wages {q.Quote.Wages:F0}, rent {q.Quote.Rent:F0}, upkeep {q.Quote.Upkeep:F0}, fees {q.Quote.Fees:F0}, tax {q.Quote.Tax:F0})";
                    }
                }
            }
            int none = seekers.Count - placements.Count;
            if (none > 0 && !(apply && HoldWanted) && placements.Count < cap && unchecked(frame - (commercial ? lastNoneCommercial : lastNoneIndustrial)) >= 4096)
            {
                if (commercial) lastNoneCommercial = frame; else lastNoneIndustrial = frame;
                double best = double.NegativeInfinity; string detail = "no compatible premises";
                foreach (var kv in quotes)
                    if (kv.Value.Decision > best)
                    {
                        best = kv.Value.Decision; var q = kv.Value;
                        detail = $"best: {seekers[kv.Key.Item1].Process.m_Output.m_Resource} advantage {q.Advantage:F0} (margin {q.Quote.Margin:F0} vs usual {q.TypicalMargin:F0}; revenue {q.Quote.Revenue:F0}, inputs {q.Quote.InputCost:F0}, wages {q.Quote.Wages:F0}, rent {q.Quote.Rent:F0})";
                    }
                Mod.Log.Info($"business-sites {none} {(commercial ? "shop" : "company")} seeker(s) with no site better than their kind's usual among {view.Free.Count} free premises; left to the game; {detail}");
            }
            Summary();
        }

        private void Summary()
        {
            uint frame = simulation.frameIndex;
            if (unchecked(frame - lastSummary) < 16384) return;
            lastSummary = frame;
            if (turnedAway.Count > 0)
            {
                Mod.Log.Info($"business-sites turned away {turnedAway.Values.Sum()} companies with no site that pays since the last summary: " +
                             string.Join(", ", turnedAway.OrderByDescending(t => t.Value).Take(8).Select(t => $"{t.Key} {t.Value}")) +
                             (nearest.Length > 0 ? $"; the nearest to paying: {nearest}" : "; none had premises that suit it free"));
                turnedAway.Clear(); nearest = ""; nearestLeft = double.NegativeInfinity;
            }
            Mod.Log.Info($"business-sites status mode={Mode}: proposed {proposed}, submitted {submitted}, settled {settled}, refused {recovered}, kept out of the game's search now {market.Held.Count} ({heldEver} turned away in all); " +
                         $"observe comparison: game agreed {agreed}, game chose differently {differed}, game had not placed {unplacedByGame}; pending {pending.Count}");
        }
    }

    // Runs the industrial half of business type by site just before the game's
    // industrial property search, which runs on a different frame from the commercial one.
    public partial class BusinessSitesIndustrialPass : GameSystemBase
    {
        private BusinessSitesSystem capability = null!;
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;
        protected override void OnCreate()
        {
            base.OnCreate();
            capability = World.GetOrCreateSystemManaged<BusinessSitesSystem>();
        }
        protected override void OnUpdate() => capability.RunIndustrialPass();
    }
}
