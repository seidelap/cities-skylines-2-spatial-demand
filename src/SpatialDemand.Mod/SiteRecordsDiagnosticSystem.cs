using System.Linq;
using Game;
using SpatialDemand.Core;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Capability: site records diagnostic. Off does nothing. Observe refreshes the
    // site records about 16 times a game day and logs a summary and the nearby view
    // around the busiest segment of each use, so the records can be checked in the
    // game before anything depends on them. It never writes to the game, so there is
    // no Apply and nothing to release.
    public partial class SiteRecordsDiagnosticSystem : CapabilitySystem
    {
        private SiteRecordsSystem sites = null!;

        protected override string CapabilityName => "site-records";

        protected override CapabilityMode RequestedMode =>
            Mod.Settings?.SiteRecords == DiagnosticMode.Observe ? CapabilityMode.Observe : CapabilityMode.Off;

        // 262144 simulation frames make a game day.
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16384;

        protected override void OnCreate()
        {
            base.OnCreate();
            sites = World.GetOrCreateSystemManaged<SiteRecordsSystem>();
        }

        public override void Release() { }
        public override void Maintain() { }

        public override void Run(bool apply)
        {
            sites.Refresh();
            var records = sites.Records;
            var counts = sites.LastCounts;
            float radius = Mod.Settings?.NearbyRadiusMetres ?? 500;
            Mod.Log.Info($"site-records: {records.Count} records from {counts.Buildings} buildings; " +
                         $"{counts.UnderConstructionSkipped} under construction without property data, {counts.NoRoad} without a road");
            foreach (SiteUse use in new[] { SiteUse.Residential, SiteUse.Commercial, SiteUse.Industrial, SiteUse.Office })
            {
                var ofUse = records.Where(r => r.Key.use == use).ToList();
                if (ofUse.Count == 0) { Mod.Log.Info($"  {use}: none"); continue; }
                Mod.Log.Info($"  {use}: {ofUse.Count} segments, units {ofUse.Sum(r => r.Value.Units)}, " +
                             $"occupied {ofUse.Sum(r => r.Value.Occupied)}, under construction {ofUse.Sum(r => r.Value.UnderConstruction)}, " +
                             $"companies {ofUse.Sum(r => r.Value.Companies)}");
                var busiest = ofUse.OrderByDescending(r => r.Value.Units + r.Value.UnderConstruction).First();
                var site = busiest.Value;
                var near = Nearby.Around(records.Values, use, site.X, site.Z, radius);
                Mod.Log.Info($"    busiest segment {busiest.Key.edge.Index} at ({site.X:F0}, {site.Z:F0}): " +
                             $"own units {site.Units}+{site.UnderConstruction} building, occupied {site.Occupied}; " +
                             $"within {radius:F0} m: supply {near.Supply:F1}, vacancy {near.Vacancy:P0}" +
                             (near.Companies > 0
                                 ? $", per company: customers {near.PerCompany(near.Customers):F0}, income {near.PerCompany(near.Income):F0}, " +
                                   $"buying {near.PerCompany(near.BuyingCost):F0}, wages {near.PerCompany(near.Wages):F0}, rent {near.PerCompany(near.Rent):F0}"
                                 : ""));
            }
        }
    }
}
