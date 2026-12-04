using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Game;
using Game.Simulation;
using Game.UI.InGame;
using SpatialDemand.Core;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    public enum DisplayMode { Off, On }

    // Capability: demand display. While on, the zoning demand bars show local demand:
    // the share of the buildings recently proposed for each zone type that had a
    // profitable fill price. A zone type with nothing judged yet keeps the game's bar.
    // Only the bars the player sees change; the game's own demand figures, which drive
    // its spawning, are untouched. Off hands the bars straight back to the game.
    public partial class DemandDisplaySystem : CapabilitySystem
    {
        private static readonly (string kind, string field)[] Bars =
        {
            ("residential-low", "m_ResidentialLowDemand"), ("residential-medium", "m_ResidentialMediumDemand"),
            ("residential-high", "m_ResidentialHighDemand"), ("commercial", "m_CommercialDemand"),
            ("industrial", "m_IndustrialDemand"), ("office", "m_OfficeDemand"),
        };

        internal readonly DemandTally Tally = new DemandTally(20);
        private CityInfoUISystem cityInfo = null!;
        private SimulationSystem simulation = null!;
        private readonly Dictionary<string, FieldInfo?> fields = new Dictionary<string, FieldInfo?>();
        private uint lastLog;

        protected override string CapabilityName => "demand-display";
        protected override CapabilityMode RequestedMode => Mod.Settings?.DemandDisplay == DisplayMode.On ? CapabilityMode.Apply : CapabilityMode.Off;
        internal bool On => Mode == CapabilityMode.Apply;

        protected override void OnCreate()
        {
            base.OnCreate();
            cityInfo = World.GetOrCreateSystemManaged<CityInfoUISystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            foreach (var (_, field) in Bars)
                fields[field] = typeof(CityInfoUISystem).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
        }

        public override void Release() { }
        public override void Maintain() { }
        // The bars go back to the game's until proposals in the next city are judged.
        protected override void ForgetCity() { Tally.Clear(); }

        public override void Run(bool apply)
        {
            if (fields.Values.Any(f => f == null))
                throw new InvalidOperationException("the game's demand bar fields were not found in this version");
            foreach (var (kind, field) in Bars)
            {
                var share = Tally.Share(kind);
                if (share != null) fields[field]!.SetValue(cityInfo, (float)share.Value);
            }
            uint frame = simulation.frameIndex;
            if (unchecked(frame - lastLog) >= 16384)
            {
                lastLog = frame;
                Mod.Log.Info("demand-display local demand: " + string.Join(", ", Bars.Select(b =>
                    $"{b.kind} {(Tally.Share(b.kind) is double s ? $"{s:P0} of {Tally.Count(b.kind)}" : "no proposals judged")}")));
            }
        }
    }

    // Feeds the display: judges the buildings the game proposes (read-only, sharing
    // judgements with the construction capability) just before they are created.
    public partial class DemandDisplayWatcher : GameSystemBase
    {
        private DemandDisplaySystem display = null!;
        private ProposalEvaluator evaluator = null!;

        protected override void OnCreate()
        {
            base.OnCreate();
            display = World.GetOrCreateSystemManaged<DemandDisplaySystem>();
            evaluator = World.GetOrCreateSystemManaged<ProposalEvaluator>();
        }

        protected override void OnUpdate()
        {
            long started = Timing.Start();
            try { Work(); }
            finally { Timing.Stop("demand display watcher", started); }
        }

        private void Work()
        {
            if (!display.On || !evaluator.AnyDefinitions) return;
            try
            {
                long waitStarted = Timing.Start();
                EntityManager.CompleteAllTrackedJobs();
                Timing.Stop(Timing.Part + "waiting for the game's jobs", waitStarted);
                var roots = evaluator.Projects();
                if (roots.Count == 0) return;
                foreach (var j in evaluator.Judge(roots, 8))
                    if (j.Kind != "other") display.Tally.Add(j.Kind, j.Build);
            }
            catch (Exception error)
            {
                Mod.Log.Error(error, "demand-display watcher failed on a batch; the bars keep their last values");
            }
        }
    }
}
