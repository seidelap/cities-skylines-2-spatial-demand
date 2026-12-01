using Colossal.Logging;
using Game;
using Game.Modding;

namespace SpatialDemand.Mod
{
    // Entry point. Each capability is a CapabilitySystem registered here with its own
    // Off / Observe / Apply setting. There are none yet: this version only loads.
    public sealed class Mod : IMod
    {
        internal static readonly ILog Log = LogManager.GetLogger("SpatialDemand").SetShowsErrorsInUI(false);

        public void OnLoad(UpdateSystem updateSystem)
        {
            Log.Info("Spatial Demand 0.6: local demand rewrite, foundation only. No capabilities are registered; the game runs unchanged.");
        }

        public void OnDispose()
        {
            CapabilitySystem.ShutdownAll();
        }
    }
}
