using Colossal.IO.AssetDatabase;
using Colossal.Logging;
using Game;
using Game.Modding;
using Game.SceneFlow;

namespace SpatialDemand.Mod
{
    // Entry point. Each capability is a CapabilitySystem registered here with its own
    // mode setting. Shared read-only services are created on demand by the
    // capabilities that use them and are not scheduled.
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
            // Capability: site records diagnostic (Off / Observe).
            updateSystem.UpdateAt<SiteRecordsDiagnosticSystem>(SystemUpdatePhase.GameSimulation);
            Log.Info($"Spatial Demand 0.6.1: local demand rewrite, step 2. Capabilities: site records diagnostic ({Settings.SiteRecords}). Nothing writes to the game.");
        }

        public void OnDispose()
        {
            CapabilitySystem.ShutdownAll();
            Settings?.UnregisterInOptionsUI();
            Settings = null;
        }
    }
}
