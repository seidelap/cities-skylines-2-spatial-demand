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
        private MarketLandValueSystem landValue = null!;
        private readonly bool[] idle = new bool[2];
        private readonly int[] lastOpen = new int[2];
        private readonly ulong[] lastLooking = new ulong[2];
        private readonly uint[] lastFull = new uint[2];
        private uint lastSummary, lastNoneCommercial, lastNoneIndustrial, lastHeldCommercial, lastHeldIndustrial;
        private bool industrialStopped;
        // Extractors are left to the game's own search, which has its own query for them:
        // these show they still find premises while the industrial search is swapped.
        private EntityQuery extractorsLooking, extractorPremisesFree;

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
            landValue = World.GetOrCreateSystemManaged<MarketLandValueSystem>();
            RequireForUpdate(GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()));
            extractorsLooking = GetEntityQuery(ComponentType.ReadOnly<Game.Companies.ExtractorCompany>(), ComponentType.ReadOnly<Game.Companies.CompanyData>(),
                ComponentType.Exclude<PropertyRenter>(), ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
            extractorPremisesFree = GetEntityQuery(ComponentType.ReadOnly<PropertyOnMarket>(), ComponentType.ReadOnly<ExtractorProperty>(),
                ComponentType.Exclude<Abandoned>(), ComponentType.Exclude<Game.Common.Destroyed>(), ComponentType.Exclude<Condemned>(),
                ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
        }

        // Nothing to undo: the game's own search takes over. Pending receipts are still
        // checked by Maintain.
        public override void Release() { ReleaseHeld("the capability left Apply"); market.SkipIdleIndustry(CapabilityName, false); }
        protected override void ForgetCity() { idle[0] = idle[1] = false; pending.Clear(); market.Held.Clear(); turnedAway.Clear(); nearest = ""; nearestLeft = double.NegativeInfinity;
            proposed = submitted = settled = recovered = agreed = differed = unplacedByGame = heldEver = 0; }

        // Waiting only makes sense while rents can fall to meet the company: while
        // market land value is acting, not merely set to.
        private bool HoldWanted => BusinessBook.ByProfit && landValue.Applied;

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
            // While rent requests are submitted or awaited, the game's industrial
            // search must leave alone the companies they are for.
            bool awaited = false;
            foreach (var p in pending.Values) if (p.Applied) { awaited = true; break; }
            market.SkipIdleIndustry(CapabilityName, Mode == CapabilityMode.Apply || awaited);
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
            // The setting is read again here: this runs on another frame than the
            // capability's own update, which is where a change of setting is acted on.
            if (Mode == CapabilityMode.Off || RequestedMode == CapabilityMode.Off || industrialStopped) return;
            try { Pass(Mode == CapabilityMode.Apply && RequestedMode == CapabilityMode.Apply, commercial: false); }
            catch (Exception error)
            {
                // Like a fault in the capability itself: stop for the session, say so once.
                industrialStopped = true;
                Mod.Log.Error(error, "business-sites industrial pass failed and is stopped for this session; the game's search places these companies");
            }
        }

        private void Pass(bool apply, bool commercial)
        {
            // With no company of this sector looking, or no premises free now that
            // one could use, there is nobody to place, and nobody to keep waiting
            // either: a company is only kept waiting where it was quoted for premises
            // and none paid. Premises still being built do not count; in a growing
            // city some always are, and waiting for the game's jobs at every pass
            // until they were finished was most of what the passes cost. What is
            // free is asked first: it waits only for the jobs that write tenant
            // lists, while asking who is looking waits for every job that touches a
            // search, households' too, which in a large city is most of a pass's wait.
            bool holding = market.HoldsAny(commercial);
            long checkStarted = Timing.Start();
            bool nothing = !holding && market.FreePremisesNow(commercial) == 0;
            Timing.Stop(Timing.Placing + "asking what is free", checkStarted);
            if (nothing) { Summary(); return; }
            checkStarted = Timing.Start();
            ulong looking = market.SeekersKey(commercial, out int lookingCount);
            Timing.Stop(Timing.Placing + "asking who is looking", checkStarted);
            if (!holding && lookingCount == 0) { Summary(); return; }
            uint frame = simulation.frameIndex;
            // A pass has to wait for the game's jobs before it reads anything, which in
            // a large city takes longer than the pass itself. So after a pass that
            // placed nobody, the next ones are skipped while the same companies are
            // looking and the same number of buildings have premises open, for up to
            // 256 frames. A company kept waiting has its search off and is not among
            // those looking; when the game switches it back on, that is a change.
            int sector = commercial ? 1 : 0;
            int open = market.PremisesOpen;
            if (idle[sector] && open == lastOpen[sector] && looking == lastLooking[sector] && unchecked(frame - lastFull[sector]) < 256) { Summary(); return; }
            idle[sector] = true; lastOpen[sector] = open; lastLooking[sector] = looking; lastFull[sector] = frame;
            long partStarted = Timing.Start();
            EntityManager.CompleteAllTrackedJobs();
            Timing.Stop(Timing.Placing + "waiting for the game's jobs", partStarted);
            var em = EntityManager;
            var economy = GetEntityQuery(ComponentType.ReadOnly<EconomyParameterData>()).GetSingleton<EconomyParameterData>();
            float radius = Mod.Settings?.NearbyRadiusMetres ?? 500;
            partStarted = Timing.Start();
            var view = market.Build(frame, radius, economy);
            Timing.Stop(Timing.Placing + "reading premises and companies", partStarted);
            // A company being kept waiting is quoted again every 256 frames rather
            // than at every pass: what it is waiting for, rents that fall, moves once a
            // day. In between it only has to be kept out of the game's search.
            bool hold = apply && HoldWanted;
            ref uint lastHeld = ref (commercial ? ref lastHeldCommercial : ref lastHeldIndustrial);
            bool quoteHeld = !hold || unchecked(frame - lastHeld) >= 256;
            if (quoteHeld) lastHeld = frame;
            else
                foreach (var held in market.Held)
                    if (held.Value.Commercial == commercial && em.HasComponent<PropertySeeker>(held.Key) && em.IsComponentEnabled<PropertySeeker>(held.Key))
                        em.SetComponentEnabled<PropertySeeker>(held.Key, false);
            var seekers = view.Seekers.Where(s => s.Commercial == commercial && !pending.ContainsKey(s.Company) && (quoteHeld || !market.Held.ContainsKey(s.Company))).ToList();
            if (seekers.Count == 0) { Summary(); return; }
            // With no premises free there is nothing to quote, but waiting companies
            // still have to be kept out of the game's search below.
            if (view.Free.Count == 0 && !(apply && HoldWanted)) { Summary(); return; }
            var margins = new double[seekers.Count, view.Free.Count];
            var quotes = new Dictionary<(int, int), BusinessBook.Explained>();
            var quoted = new bool[seekers.Count];
            partStarted = Timing.Start();
            for (int c = 0; c < seekers.Count; c++)
                for (int s = 0; s < view.Free.Count; s++)
                {
                    margins[c, s] = double.NegativeInfinity;
                    var site = view.Free[s];
                    if (!BusinessSiteMarket.Allows(site.Property, seekers[c])) continue;
                    if (!market.TryQuote(view, seekers[c], site.Place, out var q)) continue;
                    margins[c, s] = q.Decision;
                    quotes[(c, s)] = q;
                    quoted[c] = true;
                }
            Timing.Stop(Timing.Placing + "quotes", partStarted);
            int cap = Math.Max(1, Mod.Settings?.BusinessPlacementsPerPass ?? 4);
            var placements = SiteMatching.Assign(margins, cap);
            if (placements.Count > 0) idle[sector] = false;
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
            if (hold)
            {
                var placed = new HashSet<int>(placements.Select(p => p.Company));
                for (int c = 0; c < seekers.Count; c++)
                {
                    var seeker = seekers[c];
                    if (placed.Contains(c) || !em.HasComponent<PropertySeeker>(seeker.Company)) continue;
                    // Only a company the mod could judge and found no site that pays for
                    // is kept waiting. One it has no quote for (no company of its kind
                    // has premises yet to go by, or no free premises suit it), or one a
                    // free signature building would suit, is left to the game's search.
                    bool forTheGame = !quoted[c];
                    if (!forTheGame)
                        foreach (var signature in view.FreeSignature)
                            if (BusinessSiteMarket.Allows(signature, seeker)) { forTheGame = true; break; }
                    if (forTheGame)
                    {
                        if (market.Held.Remove(seeker.Company) && !em.IsComponentEnabled<PropertySeeker>(seeker.Company))
                            em.SetComponentEnabled<PropertySeeker>(seeker.Company, true);
                        continue;
                    }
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
                         $"observe comparison: game agreed {agreed}, game chose differently {differed}, game had not placed {unplacedByGame}; pending {pending.Count}; " +
                         $"left to the game: {extractorsLooking.CalculateEntityCount()} extractor companies without premises, {extractorPremisesFree.CalculateEntityCount()} extractor premises free");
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
        protected override void OnUpdate()
        {
            long started = Timing.Start();
            capability.RunIndustrialPass();
            Timing.Stop("business-sites industrial pass", started);
        }
    }
}
