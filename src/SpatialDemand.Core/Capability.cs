using System;

namespace SpatialDemand.Core
{
    // Every capability of the mod has exactly one of these settings.
    // Off: the game decides, as if the capability did not exist.
    // Observe: the capability works out what it would do and logs it; it changes nothing.
    // Apply: the capability acts.
    public enum CapabilityMode { Off, Observe, Apply }

    // What a capability provides to its switch. The switch decides when each is called.
    public interface ICapabilityHooks
    {
        // Undo everything Apply changed in the game. Called once whenever the capability
        // leaves Apply for any reason: a setting change, a fault, or shutdown.
        void Release();

        // Bookkeeping that must continue even when the capability is Off, such as
        // checking receipts for actions submitted earlier. It must not start new actions.
        void Maintain();

        // The capability's work. apply is false in Observe.
        void Run(bool apply);
    }

    // Enforces the switching rule for one capability, independently of every other one:
    // Off means vanilla, leaving Apply always releases, maintenance always runs, and a
    // fault turns only this capability Off for the rest of the session.
    public sealed class CapabilitySwitch
    {
        public CapabilityMode Current { get; private set; } = CapabilityMode.Off;
        public bool Faulted { get; private set; }
        public Exception? Fault { get; private set; }

        // Advance one update. Returns the mode before the step so callers can log changes.
        // Never throws: a failure inside a hook faults this capability instead.
        public CapabilityMode Step(CapabilityMode requested, ICapabilityHooks hooks)
        {
            if (hooks == null) throw new ArgumentNullException(nameof(hooks));
            var previous = Current;
            try
            {
                var effective = Faulted ? CapabilityMode.Off : requested;
                bool leavingApply = Current == CapabilityMode.Apply && effective != CapabilityMode.Apply;
                // Record the new mode first, so a release that throws is never retried.
                Current = effective;
                if (leavingApply) hooks.Release();
                hooks.Maintain();
                if (Current != CapabilityMode.Off) hooks.Run(Current == CapabilityMode.Apply);
            }
            catch (Exception error)
            {
                FaultWith(error, hooks);
            }
            return previous;
        }

        // Called when the mod unloads or the world is destroyed.
        public void Shutdown(ICapabilityHooks hooks)
        {
            if (hooks == null) throw new ArgumentNullException(nameof(hooks));
            if (Current != CapabilityMode.Apply) { Current = CapabilityMode.Off; return; }
            Current = CapabilityMode.Off;
            try { hooks.Release(); }
            catch (Exception error) { if (!Faulted) { Faulted = true; Fault = error; } }
        }

        private void FaultWith(Exception error, ICapabilityHooks hooks)
        {
            bool wasApplying = Current == CapabilityMode.Apply;
            if (!Faulted) { Faulted = true; Fault = error; }
            Current = CapabilityMode.Off;
            // Best effort: a release that itself fails cannot be retried safely.
            if (wasApplying)
                try { hooks.Release(); } catch { }
        }
    }
}
