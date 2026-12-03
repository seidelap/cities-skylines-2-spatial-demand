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

        // Whether the capability is acting now: false after a fault, whatever the setting says.
        internal bool Applied => modeSwitch.Current == CapabilityMode.Apply;

        public abstract void Release();
        public abstract void Maintain();
        public abstract void Run(bool apply);

        protected override void OnCreate()
        {
            base.OnCreate();
            Live.Add(this);
        }

        // Forget everything remembered about the city that was loaded. Systems live for
        // the whole game session, so without this a second load would carry the first
        // city's streets, companies and households into the next. It must not touch
        // the game: what Apply changed is still handled by Release.
        protected virtual void ForgetCity() { }

        // Called once when the capability becomes Off, after Release. Off means as if
        // the capability did not exist, so what it had worked out about the city goes
        // too: switched on again later, it starts from the city as it is then. Receipts
        // still awaited are not part of that; Maintain goes on checking them.
        protected virtual void SwitchedOff() { }

        // Whether a save's record of this capability is in a format this version reads.
        internal static bool KnownFormat(string name, int format, int known)
        {
            if (format == known) return true;
            Mod.Log.Warn($"{name}: the save holds its record in format {format}; this version reads format {known}, so it starts without the record");
            return false;
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            try
            {
                ForgetCity();
                if (modeSwitch.Current != CapabilityMode.Off)
                    Mod.Log.Info($"{CapabilityName} cleared what it remembered of the previous city before a load");
            }
            catch (System.Exception error) { Mod.Log.Error(error, $"{CapabilityName} could not clear its memory before a load"); }
        }

        protected override void OnUpdate()
        {
            long started = Timing.Start();
            var previous = modeSwitch.Step(RequestedMode, this);
            Timing.Stop(CapabilityName, started);
            Timing.Report(World.GetOrCreateSystemManaged<Game.Simulation.SimulationSystem>().frameIndex);
            if (previous != modeSwitch.Current)
            {
                Mod.Log.Info($"{CapabilityName} mode {previous} -> {modeSwitch.Current}");
                if (modeSwitch.Current == CapabilityMode.Off)
                    try { SwitchedOff(); }
                    catch (System.Exception error) { Mod.Log.Error(error, $"{CapabilityName} could not clear its memory when switched off"); }
            }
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
