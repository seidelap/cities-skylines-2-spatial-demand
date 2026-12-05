using System;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;

namespace SpatialDemand.Mod
{
    // Capability: construction by fill price. Each building the game proposes is judged
    // by the highest rent at which it would fill, counting homes and premises already
    // under construction as competition. Observe logs the judgement. Apply deletes
    // proposals whose fill price does not cover the rent on floor-value land, before the
    // game turns them into buildings.
    //
    // A separate switch lets the game propose buildings even when its citywide demand bar
    // is empty, so the gate alone decides. That is done by the bypass pair below, only
    // while this capability is applied.
    public partial class ConstructionGateSystem : CapabilitySystem
    {
        private ProposalEvaluator evaluator = null!;
        private PredictionCheckSystem check = null!;
        private SimulationSystem simulation = null!;
        private EntityQuery children;
        internal bool ForcedBatch;
        private long judged, built, rejected;
        private uint lastSummary;
        private readonly Dictionary<string, int> reasons = new Dictionary<string, int>();

        protected override string CapabilityName => "construction";
        protected override CapabilityMode RequestedMode => Mod.Settings?.Construction ?? CapabilityMode.Off;

        internal bool BypassWanted => Mode == CapabilityMode.Apply && (Mod.Settings?.ConstructionIgnoresCitywideDemand ?? false);

        protected override void OnCreate()
        {
            base.OnCreate();
            evaluator = World.GetOrCreateSystemManaged<ProposalEvaluator>();
            check = World.GetOrCreateSystemManaged<PredictionCheckSystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            children = GetEntityQuery(ComponentType.ReadOnly<OwnerDefinition>(), ComponentType.ReadOnly<CreationDefinition>());
        }

        public override void Release()
        {
            World.GetExistingSystemManaged<ConstructionBypassSystem>()?.Restore();
        }

        protected override void ForgetCity() { ForcedBatch = false; judged = built = rejected = 0; }

        // The spawner's proposals are created at the end of the frame it ran in, so a
        // batch made past the demand bars is in front of this update or was never made.
        // The flag therefore lasts one update. Left set, it would mark as forced, and
        // after Apply was switched off delete, the next batch the game proposes itself.
        protected override void OnUpdate()
        {
            base.OnUpdate();
            ForcedBatch = false;
        }

        public override void Maintain()
        {
            // A batch proposed past the demand bars must never leak if Apply was switched off
            // before it arrived.
            if (ForcedBatch && Mode != CapabilityMode.Apply && evaluator.AnyDefinitions)
            {
                EntityManager.CompleteAllTrackedJobs();
                var roots = evaluator.Projects();
                if (roots.Count > 0) { Remove(roots); Mod.Log.Info($"construction discarded {roots.Count} proposal(s) made past the demand bars after Apply was switched off"); }
            }
        }

        public override void Run(bool apply)
        {
            if (!evaluator.AnyDefinitions) { Summary(); return; }
            long waitStarted = Timing.Start();
            EntityManager.CompleteAllTrackedJobs();
            Timing.Stop(Timing.Part + "waiting for the game's jobs", waitStarted);
            var roots = evaluator.Projects();
            if (roots.Count == 0) { Summary(); return; }
            bool forced = ForcedBatch;
            var judgements = evaluator.Judge(roots, 8);
            var rejectedNow = new List<Entity>();
            foreach (var j in judgements)
            {
                judged++;
                reasons.TryGetValue(j.Reason, out int n); reasons[j.Reason] = n + 1;
                if (j.Build) built++; else { rejected++; rejectedNow.Add(j.Definition); }
                check.NoteJudgement(j, apply);
                // A lot the game proposes again soon after is decided the same way, quietly.
                if (!j.Repeat || j.Build)
                    Mod.Log.Info($"construction {(apply ? (j.Build ? "build" : "reject") : (j.Build ? "would build" : "would reject"))}{(forced ? " (past the demand bars)" : "")}{(j.Repeat ? " (same lot again)" : "")}: {ProposalEvaluator.Describe(j)}");
            }
            // Proposals beyond the judging limit are not judged; under Apply they wait.
            var unjudged = roots.Where(r => judgements.All(j => j.Definition != r)).ToList();
            if (apply) Remove(rejectedNow.Concat(unjudged).ToList());
            Summary();
        }

        private void Remove(List<Entity> roots)
        {
            var em = EntityManager;
            var owners = new HashSet<OwnerDefinition>();
            foreach (var e in roots)
            {
                if (!em.Exists(e)) continue;
                var d = em.GetComponentData<CreationDefinition>(e);
                var o = em.GetComponentData<ObjectDefinition>(e);
                owners.Add(new OwnerDefinition { m_Prefab = d.m_Prefab, m_Position = o.m_Position, m_Rotation = o.m_Rotation });
            }
            using (var owned = children.ToEntityArray(Allocator.Temp))
                foreach (var e in owned)
                    if (owners.Contains(em.GetComponentData<OwnerDefinition>(e))) em.DestroyEntity(e);
            foreach (var e in roots) if (em.Exists(e)) em.DestroyEntity(e);
        }

        private void Summary()
        {
            uint frame = simulation.frameIndex;
            if (unchecked(frame - lastSummary) < 16384) return;
            lastSummary = frame;
            Mod.Log.Info($"construction status mode={Mode}, past-the-bars={BypassWanted}: judged {judged} ({evaluator.Reused} repeats of a recent lot), build {built}, reject {rejected}; " +
                         $"reasons {string.Join(", ", reasons.Select(r => r.Key + "=" + r.Value))}");
        }
    }

    // Lets the game's zone spawner propose buildings with its citywide demand bars
    // empty, by setting its fast-spawn flag around that one system. The same flag also
    // makes construction instant if anything else reads it while it is set, so it is
    // restored by the paired system that runs right after the spawner. Both share the
    // spawner's interval and inherit its offset.
    public partial class ConstructionBypassSystem : GameSystemBase
    {
        private ZoneSpawnSystem spawn = null!;
        private ConstructionGateSystem gate = null!;
        private bool changed, previous;

        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;

        protected override void OnCreate()
        {
            base.OnCreate();
            spawn = World.GetOrCreateSystemManaged<ZoneSpawnSystem>();
            gate = World.GetOrCreateSystemManaged<ConstructionGateSystem>();
        }

        protected override void OnUpdate()
        {
            Restore();
            if (!gate.BypassWanted) return;
            previous = spawn.debugFastSpawn;
            changed = true;
            gate.ForcedBatch = true;
            spawn.debugFastSpawn = true;
        }

        internal void Restore()
        {
            if (!changed) return;
            spawn.debugFastSpawn = previous;
            changed = false;
        }

        protected override void OnDestroy() { Restore(); base.OnDestroy(); }
    }

    public partial class ConstructionBypassRestoreSystem : GameSystemBase
    {
        public override int GetUpdateInterval(SystemUpdatePhase phase) => 16;
        protected override void OnUpdate() => World.GetExistingSystemManaged<ConstructionBypassSystem>()?.Restore();
    }
}
