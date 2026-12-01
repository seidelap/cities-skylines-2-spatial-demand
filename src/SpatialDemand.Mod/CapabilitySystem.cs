using System.Collections.Generic;
using Game;
using SpatialDemand.Core;

namespace SpatialDemand.Mod
{
    // Base for every capability. A capability reads its own Off / Observe / Apply
    // setting and supplies Release, Maintain and Run; the tested CapabilitySwitch in
    // the core decides when each is called. A capability must not call into another
    // capability: shared read-only services are the only things they have in common.
    public abstract partial class CapabilitySystem : GameSystemBase, ICapabilityHooks
    {
        private static readonly List<CapabilitySystem> Live = new List<CapabilitySystem>();
        private readonly CapabilitySwitch modeSwitch = new CapabilitySwitch();
        private bool faultReported;

        // Short name used in logs, for example "business-sites".
        protected abstract string CapabilityName { get; }

        // The mode the player selected for this capability.
        protected abstract CapabilityMode RequestedMode { get; }

        // The mode actually in force: Off after a fault, whatever was requested.
        protected CapabilityMode Mode => modeSwitch.Current;

        public abstract void Release();
        public abstract void Maintain();
        public abstract void Run(bool apply);

        protected override void OnCreate()
        {
            base.OnCreate();
            Live.Add(this);
        }

        protected override void OnUpdate()
        {
            var previous = modeSwitch.Step(RequestedMode, this);
            if (previous != modeSwitch.Current)
                Mod.Log.Info($"{CapabilityName} mode {previous} -> {modeSwitch.Current}");
            if (modeSwitch.Faulted && !faultReported)
            {
                faultReported = true;
                Mod.Log.Error(modeSwitch.Fault!, $"{CapabilityName} stopped for this session and is Off; the game decides. Other capabilities continue.");
            }
        }

        protected override void OnDestroy()
        {
            Shutdown();
            Live.Remove(this);
            base.OnDestroy();
        }

        private void Shutdown()
        {
            var before = modeSwitch.Current;
            modeSwitch.Shutdown(this);
            if (before == CapabilityMode.Apply)
                Mod.Log.Info($"{CapabilityName} released on shutdown");
        }

        // Called when the mod unloads, so no capability leaves game data changed.
        internal static void ShutdownAll()
        {
            foreach (var capability in Live.ToArray()) capability.Shutdown();
        }
    }
}
