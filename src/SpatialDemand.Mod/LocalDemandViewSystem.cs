using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using SpatialDemand.Core;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnderConstruction = Game.Objects.UnderConstruction;

namespace SpatialDemand.Mod
{
    // One layer of the mod's map view. Its status type is one no street has, so the game
    // colours nothing for it and the view system writes the colours. Only one layer of
    // the view shows at a time.
    public class LocalDemandInfomodePrefab : NetStatusInfomodePrefab
    {
        public override bool CanActivateBoth(InfomodePrefab other) =>
            !(other is LocalDemandInfomodePrefab) && base.CanActivateBoth(other);
    }

    // The mod's own map view, "Local demand", added to the game's info view menu while
    // the setting is on. It colours streets by one of three layers:
    //   Vacancy        share of homes and premises on the street that stand empty
    //   Rent pressure  where market land value last stepped down or up
    //   Wage premium   the average local wage premium at workplaces on the street
    // The game recolours every street each frame an info view is open; this runs right
    // after that and writes its own colours over the streets it has a value for. It
    // changes nothing but those colours, and only while this view is open.
    public partial class LocalDemandViewSystem : GameSystemBase
    {
        public const string ViewName = "SpatialDemandLocalDemand";
        private static readonly string[] LayerNames = { "SpatialDemandVacancy", "SpatialDemandRentPressure", "SpatialDemandWagePremium" };

        private PrefabSystem prefabs = null!;
        private ToolSystem tools = null!;
        private SimulationSystem simulation = null!;
        private InfoviewInitializeSystem infoviews = null!;
        private MarketLandValueSystem landValue = null!;
        private LocalWageSystem wages = null!;
        private EntityQuery buildings;
        private InfoviewPrefab? view;
        private readonly LocalDemandInfomodePrefab?[] layers = new LocalDemandInfomodePrefab?[LayerNames.Length];
        private readonly Dictionary<Entity, byte> edgeValues = new Dictionary<Entity, byte>();
        private readonly Dictionary<Entity, byte> nodeValues = new Dictionary<Entity, byte>();
        private int shownLayer = -1;
        private uint refreshedFrame = uint.MaxValue;
        private int refreshCountdown;
        private bool created, surveyed, stopped;

        private static bool Wanted => Mod.Settings?.LocalDemandView == DisplayMode.On;

        protected override void OnCreate()
        {
            base.OnCreate();
            prefabs = World.GetOrCreateSystemManaged<PrefabSystem>();
            tools = World.GetOrCreateSystemManaged<ToolSystem>();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            infoviews = World.GetOrCreateSystemManaged<InfoviewInitializeSystem>();
            landValue = World.GetOrCreateSystemManaged<MarketLandValueSystem>();
            wages = World.GetOrCreateSystemManaged<LocalWageSystem>();
            buildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.ReadOnly<Renter>() },
                Any = new[]
                {
                    ComponentType.ReadOnly<ResidentialProperty>(), ComponentType.ReadOnly<CommercialProperty>(),
                    ComponentType.ReadOnly<IndustrialProperty>(), ComponentType.ReadOnly<OfficeProperty>(),
                },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Abandoned>(), ComponentType.ReadOnly<Condemned>(), ComponentType.ReadOnly<UnderConstruction>() },
            });
            if (Wanted) CreateView();
        }

        protected override void OnGamePreload(Colossal.Serialization.Entities.Purpose purpose, Game.GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            edgeValues.Clear(); nodeValues.Clear(); shownLayer = -1; refreshedFrame = uint.MaxValue;
        }

        // Adds the view and its layers to the game's prefabs. Done once, at start-up,
        // and only when the setting is on, so with it off the game has nothing of this.
        private void CreateView()
        {
            if (created) return;
            created = true;
            try
            {
                string icon = "Media/Game/Icons/LandValue.svg";
                int group = 0, priority = 1000;
                if (prefabs.TryGetPrefab(new PrefabID(nameof(InfoviewPrefab), "LandValue"), out var found) && found is InfoviewPrefab template)
                {
                    icon = template.m_IconPath; group = template.m_Group; priority = template.m_Priority + 1;
                }
                (Color low, Color medium, Color high, string lowLabel, string highLabel)[] looks =
                {
                    (new Color(0.2f, 0.7f, 0.25f), new Color(0.95f, 0.85f, 0.2f), new Color(0.85f, 0.15f, 0.15f), "Low", "High"),
                    (new Color(0.2f, 0.45f, 0.9f), new Color(0.85f, 0.85f, 0.85f), new Color(0.9f, 0.25f, 0.15f), "Low", "High"),
                    (new Color(0.2f, 0.45f, 0.9f), new Color(0.85f, 0.85f, 0.85f), new Color(0.95f, 0.55f, 0.1f), "Low", "High"),
                };
                var modes = new InfomodeInfo[LayerNames.Length];
                for (int i = 0; i < LayerNames.Length; i++)
                {
                    var layer = ScriptableObject.CreateInstance<LocalDemandInfomodePrefab>();
                    layer.name = LayerNames[i];
                    layer.m_Type = NetStatusType.OilFlow;
                    layer.m_Range = new Bounds1(0f, 1f);
                    layer.m_Low = looks[i].low; layer.m_Medium = looks[i].medium; layer.m_High = looks[i].high;
                    layer.m_Steps = 11;
                    layer.m_LegendType = GradientLegendType.Gradient;
                    layer.m_LowLabelId = looks[i].lowLabel; layer.m_HighLabelId = looks[i].highLabel;
                    layer.m_Priority = i;
                    if (!prefabs.AddPrefab(layer)) throw new InvalidOperationException("the game refused the layer " + LayerNames[i]);
                    layers[i] = layer;
                    // Only the first layer shows when the view opens; the others are switched on in its panel.
                    modes[i] = new InfomodeInfo { m_Mode = layer, m_Priority = i, m_Supplemental = i > 0 };
                }
                var prefab = ScriptableObject.CreateInstance<InfoviewPrefab>();
                prefab.name = ViewName;
                prefab.m_Infomodes = modes;
                prefab.m_IconPath = icon;
                prefab.m_Group = group;
                prefab.m_Priority = priority;
                if (!prefabs.AddPrefab(prefab)) throw new InvalidOperationException("the game refused the view");
                view = prefab;
                Mod.Log.Info($"local-demand view added to the info view menu (group {group}, priority {priority}, icon {icon})");
            }
            catch (Exception error)
            {
                view = null;
                stopped = true;
                Mod.Log.Error(error, "local-demand view could not be added; the game's own views are unaffected");
            }
        }

        protected override void OnUpdate()
        {
            if (stopped || !Wanted) return;
            try
            {
                if (!surveyed && simulation.frameIndex > 0) { surveyed = true; Survey(); }
                if (view == null || tools.activeInfoview != view) { shownLayer = -1; return; }
                Show();
            }
            catch (Exception error)
            {
                stopped = true;
                Mod.Log.Error(error, "local-demand view stopped for this session; the game's own views are unaffected");
            }
        }

        // Logs the info views the game has, once, so what exists can be compared with
        // what this view adds.
        private void Survey()
        {
            var lines = new List<string>();
            foreach (var infoview in infoviews.infoviews.OrderBy(v => v.m_Group).ThenBy(v => v.m_Priority))
            {
                var modes = tools.GetInfomodes(infoview);
                lines.Add($"{infoview.name} [{string.Join(", ", modes.Select(m => m.m_Mode.name + ":" + Kind(m.m_Mode)))}]");
            }
            Mod.Log.Info($"local-demand view: the game has {lines.Count} info views:");
            foreach (var line in lines) Mod.Log.Info("  " + line);
        }

        private static string Kind(InfomodePrefab mode)
        {
            string type = mode.GetType().Name.Replace("InfomodePrefab", "");
            foreach (var name in new[] { "m_Type", "m_Service", "m_AreaType" })
            {
                var field = mode.GetType().GetField(name);
                if (field != null) return type + "=" + field.GetValue(mode);
            }
            return type;
        }

        private void Show()
        {
            var em = EntityManager;
            // The layer that is switched on, by its place in the panel.
            int layer = -1, index = 0;
            for (int i = 0; i < layers.Length; i++)
            {
                if (layers[i] == null || !prefabs.TryGetEntity(layers[i]!, out var entity) || !em.HasComponent<InfomodeActive>(entity)) continue;
                layer = i; index = em.GetComponentData<InfomodeActive>(entity).m_Index;
                break;
            }
            if (layer < 0) { shownLayer = -1; return; }

            uint frame = simulation.frameIndex;
            if (layer != shownLayer || refreshedFrame == uint.MaxValue || unchecked(frame - refreshedFrame) >= 256 || --refreshCountdown <= 0)
            {
                bool first = layer != shownLayer;
                shownLayer = layer; refreshedFrame = frame; refreshCountdown = 300;
                Refresh(layer);
                if (first) Mod.Log.Info($"local-demand view shows {LayerNames[layer]}: {edgeValues.Count} streets coloured");
            }

            em.CompleteAllTrackedJobs();
            foreach (var e in edgeValues)
                if (em.Exists(e.Key) && em.HasComponent<EdgeColor>(e.Key))
                    em.SetComponentData(e.Key, new EdgeColor((byte)index, e.Value, e.Value));
            foreach (var n in nodeValues)
                if (em.Exists(n.Key) && em.HasComponent<NodeColor>(n.Key))
                    em.SetComponentData(n.Key, new NodeColor((byte)index, n.Value));
        }

        private static byte Scale(double share) => (byte)Math.Round(255 * Math.Min(1, Math.Max(0, share)));

        // Works out the value of every street for a layer.
        private void Refresh(int layer)
        {
            var em = EntityManager;
            edgeValues.Clear(); nodeValues.Clear();
            if (layer == 0)
            {
                var units = new Dictionary<Entity, (int units, int occupied)>();
                using var list = buildings.ToEntityArray(Allocator.Temp);
                foreach (var b in list)
                {
                    var edge = em.GetComponentData<Building>(b).m_RoadEdge;
                    if (edge == Entity.Null) continue;
                    var prefab = em.GetComponentData<PrefabRef>(b).m_Prefab;
                    if (!em.HasComponent<BuildingPropertyData>(prefab)) continue;
                    int n = em.GetComponentData<BuildingPropertyData>(prefab).CountProperties();
                    if (n <= 0) continue;
                    units.TryGetValue(edge, out var u);
                    units[edge] = (u.units + n, u.occupied + Math.Min(n, em.GetBuffer<Renter>(b, true).Length));
                }
                foreach (var u in units) edgeValues[u.Key] = Scale(1.0 - (double)u.Value.occupied / u.Value.units);
            }
            else if (layer == 1)
            {
                foreach (var street in landValue.Streets())
                {
                    if (!street.hasUnits) continue;
                    edgeValues[street.edge] = street.last == LandValueStep.Down ? (byte)0 : street.last == LandValueStep.Up ? (byte)255 : (byte)128;
                }
            }
            else
            {
                var sums = new Dictionary<Entity, (double sum, int n)>();
                foreach (var premium in wages.Premiums)
                {
                    var company = premium.Key;
                    if (!em.Exists(company) || !em.HasComponent<PropertyRenter>(company)) continue;
                    var site = em.GetComponentData<PropertyRenter>(company).m_Property;
                    if (site == Entity.Null || !em.HasComponent<Building>(site)) continue;
                    var edge = em.GetComponentData<Building>(site).m_RoadEdge;
                    if (edge == Entity.Null) continue;
                    sums.TryGetValue(edge, out var s);
                    sums[edge] = (s.sum + premium.Value, s.n + 1);
                }
                // The middle of the scale is no premium; the ends are the largest premium
                // on any street now, or 5 % if none is that large, so small premiums show.
                double most = 0.05;
                foreach (var s in sums) most = Math.Max(most, Math.Abs(s.Value.sum / s.Value.n));
                foreach (var s in sums) edgeValues[s.Key] = Scale(0.5 + 0.5 * (s.Value.sum / s.Value.n) / most);
            }
            // A junction takes the strongest value of the streets that meet there.
            foreach (var e in edgeValues)
            {
                if (!em.Exists(e.Key) || !em.HasComponent<Edge>(e.Key)) continue;
                var ends = em.GetComponentData<Edge>(e.Key);
                foreach (var node in new[] { ends.m_Start, ends.m_End })
                    if (!nodeValues.TryGetValue(node, out byte known) || Math.Abs(e.Value - 128) > Math.Abs(known - 128)) nodeValues[node] = e.Value;
            }
        }
    }
}
