using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Each capability is a self-contained system with its own Off / Observe / Apply
    // setting. Shared read-only services (BusinessQuotes, ConstructionHousingSystem)
    // are created on demand by the capabilities that use them and are not scheduled.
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
            // Capability: business type by site.
            updateSystem.UpdateAt<BusinessChoiceSystem>(SystemUpdatePhase.GameSimulation);
            // Capability: construction gate, with its optional citywide-demand bypass.
            updateSystem.UpdateBefore<ConstructionProposalSystem, ZoneSpawnSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateAfter<ConstructionProposalRestoreSystem, ZoneSpawnSystem>(SystemUpdatePhase.GameSimulation);
            updateSystem.UpdateBefore<ConstructionChoiceSystem, GenerateObjectsSystem>(SystemUpdatePhase.Modification1);
            Log.Info("Spatial Demand 0.6: local demand foundation. Capabilities: business type by site and construction gate, each Off / Observe / Apply. Shopping, wages and housing choice stay with the game.");
        }

        public void OnDispose()
        {
            World.DefaultGameObjectInjectionWorld?.GetExistingSystemManaged<ConstructionProposalSystem>()?.Restore();
            World.DefaultGameObjectInjectionWorld?.EntityManager.CompleteAllTrackedJobs();
            Settings?.UnregisterInOptionsUI();
            Settings = null;
            // No vanilla system is disabled; the temporary proposal flag is restored above.
        }
    }
}
