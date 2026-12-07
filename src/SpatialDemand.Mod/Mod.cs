using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Simulation;
using Game.UI.InGame;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Entry point. Each capability is a CapabilitySystem registered here with its own
    // mode setting, all Off by default. Shared read-only services (site records, the
    // business book and site market, the home score adapter, the housing projection, the
    // proposal evaluator) are created on demand and not scheduled, except the seeker
    // recorder, which must read households just before the game's home search, and
    // the sales meter, which watches shops' stock.
    public sealed class Mod : IMod
    {
        internal static readonly ILog Log = LogManager.GetLogger("SpatialDemand").SetShowsErrorsInUI(false);
        internal static Settings? Settings;

        public void OnLoad(UpdateSystem updateSystem)
        {
            Settings = new Settings(this);
            Settings.RegisterInOptionsUI();
            GameManager.instance.localizationManager.AddSource("en-US", new Locale(Settings));
            AssetDatabase.global.LoadSettings("SpatialDemand", Settings, new Settings(this));

            // Shared service that has to watch the game: recent home seekers.
            updateSystem.UpdateBefore<SeekerRecorder, HouseholdFindPropertySystem>(SystemUpdatePhase.GameSimulation);
            // Capability: home choice, just before the game's own home search (after the recorder has seen the seekers).
            updateSystem.UpdateBefore<HomeChoiceSystem, HouseholdFindPropertySystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<HomeChoiceSystem, SeekerRecorder>(SystemUpdatePhase.GameSimulation);
            // Capability: business type by site, just before each sector's own search.
            updateSystem.UpdateBefore<BusinessSitesSystem, CommercialFindPropertySystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<BusinessSitesIndustrialPass, IndustrialFindPropertySystem>(SystemUpdatePhase.GameSimulation);
            // Capability: market land value, beside the game's land value update.
            updateSystem.UpdateBefore<MarketLandValueSystem, LandValueSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<MarketLandValueStepper, MarketLandValueSystem>(SystemUpdatePhase.GameSimulation);
            // Capability: construction by fill price, plus the pair that bypasses the bars.
            updateSystem.UpdateBefore<ConstructionBypassSystem, ZoneSpawnSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<ConstructionBypassRestoreSystem, ZoneSpawnSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<ConstructionGateSystem, Game.Tools.GenerateObjectsSystem>(SystemUpdatePhase.Modification1);
            // Capability: demand display. Its watcher judges proposals before the gate can remove any.
            updateSystem.UpdateBefore<DemandDisplayWatcher, ConstructionGateSystem>(SystemUpdatePhase.Modification1);
            updateSystem.UpdateAfter<DemandDisplaySystem, CityInfoUISystem>(SystemUpdatePhase.UIUpdate);
            // The mod's own map view, drawn right after the game colours the streets.
            updateSystem.UpdateAfter<LocalDemandViewSystem, Game.Rendering.NetColorSystem>(SystemUpdatePhase.Rendering);
            // Capability: site-led company entry.
            updateSystem.UpdateAt<CompanyEntrySystem>(SystemUpdatePhase.GameSimulation);
            // Shared service: travel times by the game's own route search.
            updateSystem.UpdateAt<TravelTimeService>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAt<ViaSurveySystem>(SystemUpdatePhase.GameSimulation);
            // Capability: business move-out by fit.
            updateSystem.UpdateAt<CompanyExitSystem>(SystemUpdatePhase.GameSimulation);
            // Capability: job choice by pay and commute; its gate just before the game's job search acts.
            updateSystem.UpdateAt<JobChoiceSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<JobChoiceGate, Game.Simulation.FindJobSystem>(SystemUpdatePhase.GameSimulation);
            // Capability: outside trade prices with depth, right after the game's trade update.
            updateSystem.UpdateAfter<TradePriceSystem, TradeSystem>(SystemUpdatePhase.GameSimulation);
            // Capability: local wages.
            updateSystem.UpdateAt<LocalWageSystem>(SystemUpdatePhase.GameSimulation);
            // Diagnostic for the staffing projection used in business quotes.
            updateSystem.UpdateAt<StaffingDiagnosticSystem>(SystemUpdatePhase.GameSimulation);
            // Shared service that watches shops' stock to measure what they sell.
            updateSystem.UpdateAt<SalesMeterSystem>(SystemUpdatePhase.GameSimulation);
            // Diagnostic: predictions against results (Off / Observe).
            updateSystem.UpdateAt<PredictionCheckSystem>(SystemUpdatePhase.GameSimulation);
            // Diagnostic: site records (Off / Observe).
            updateSystem.UpdateAt<SiteRecordsDiagnosticSystem>(SystemUpdatePhase.GameSimulation);

            var s = Settings;
            Log.Info($"Spatial Demand 0.19.0: local demand model. Business sites {s.BusinessSites}, market land value {s.MarketLandValue}, home choice {s.HomeChoice}, " +
                     $"construction {s.Construction} (ignore bars {s.ConstructionIgnoresCitywideDemand}), demand display {s.DemandDisplay}, " +
                     $"company entry {s.CompanyEntry}, company exit {s.CompanyExit}, job choice {s.JobChoice}, trade prices {s.TradePrices}, local wages {s.LocalWages} (experimental), local demand view {s.LocalDemandView}, site records {s.SiteRecords}, prediction check {s.PredictionCheck}.");
        }

        public void OnDispose()
        {
            CapabilitySystem.ShutdownAll();
            World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<ConstructionBypassSystem>()?.Restore();
            Settings?.UnregisterInOptionsUI();
            Settings = null;
        }
    }
}
