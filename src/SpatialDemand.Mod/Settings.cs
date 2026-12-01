using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;

namespace SpatialDemand.Mod
{
    public enum CapabilityMode { Off, Observe, Apply }

    // One self-contained capability per group. Each has its own Off / Observe / Apply
    // setting: Off hands the decision back to the game, Observe only logs, Apply acts.
    // Capabilities not yet built have no setting, so nothing here promises behaviour
    // that does not exist.
    [FileLocation("SpatialDemand")]
    [SettingsUIGroupOrder(BusinessGroup, ConstructionGroup, EstimatesGroup)]
    [SettingsUIShowGroupName(BusinessGroup, ConstructionGroup, EstimatesGroup)]
    public sealed class Settings : ModSetting
    {
        public const string Section = "Main";
        public const string BusinessGroup = "Business";
        public const string ConstructionGroup = "Construction";
        public const string EstimatesGroup = "Estimates";

        public Settings(IMod mod) : base(mod) { SetDefaults(); }

        [SettingsUISection(Section, BusinessGroup)]
        public CapabilityMode BusinessSites { get; set; }
        [SettingsUISection(Section, BusinessGroup)]
        public int BusinessRangeMetres { get; set; }

        [SettingsUISection(Section, ConstructionGroup)]
        public CapabilityMode Construction { get; set; }
        [SettingsUISection(Section, ConstructionGroup)]
        public bool ConstructionIgnoresCitywideDemand { get; set; }
        [SettingsUISection(Section, ConstructionGroup)]
        public int ConstructionCostPerCell { get; set; }
        [SettingsUISection(Section, ConstructionGroup)]
        public int ConstructionPaybackDays { get; set; }

        [SettingsUISection(Section, EstimatesGroup)]
        public float TravelTimeValuePerHour { get; set; }
        [SettingsUISection(Section, EstimatesGroup)]
        public float TravelSpeedKph { get; set; }

        public override void SetDefaults()
        {
            BusinessSites = CapabilityMode.Observe; BusinessRangeMetres = 0;
            Construction = CapabilityMode.Off; ConstructionIgnoresCitywideDemand = false;
            ConstructionCostPerCell = 1000; ConstructionPaybackDays = 32;
            TravelTimeValuePerHour = 1; TravelSpeedKph = 30;
        }
    }

    public sealed class Locale : IDictionarySource
    {
        private readonly Settings settings;
        public Locale(Settings settings) { this.settings = settings; }
        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors,
            Dictionary<string, int> indexCounts) => new Dictionary<string, string>
        {
            [settings.GetSettingsLocaleID()] = "Spatial Demand",
            [settings.GetOptionTabLocaleID(Settings.Section)] = "Main",
            [settings.GetOptionGroupLocaleID(Settings.BusinessGroup)] = "Business type by site",
            [settings.GetOptionGroupLocaleID(Settings.ConstructionGroup)] = "Construction (experimental)",
            [settings.GetOptionGroupLocaleID(Settings.EstimatesGroup)] = "Shared estimates",

            [settings.GetEnumValueLocaleID(CapabilityMode.Off)] = "Off (game decides)",
            [settings.GetEnumValueLocaleID(CapabilityMode.Observe)] = "Observe (log only)",
            [settings.GetEnumValueLocaleID(CapabilityMode.Apply)] = "Apply",

            [settings.GetOptionLabelLocaleID(nameof(Settings.BusinessSites))] = "Business type by site",
            [settings.GetOptionDescLocaleID(nameof(Settings.BusinessSites))] = "Compare compatible business types at vacant premises. Off leaves business entry entirely to the game. Observe logs proposals and reasons. Apply opens at most one additional company per game day; the game's own entry continues. Use a disposable test city.",
            [settings.GetOptionLabelLocaleID(nameof(Settings.BusinessRangeMetres))] = "Optional forecast distance limit (metres; 0 means none)",
            [settings.GetOptionDescLocaleID(nameof(Settings.BusinessRangeMetres))] = "Zero compares the bounded supplier and buyer sample without a distance cutoff. Positive values limit the forecast only.",

            [settings.GetOptionLabelLocaleID(nameof(Settings.Construction))] = "Construction gate",
            [settings.GetOptionDescLocaleID(nameof(Settings.Construction))] = "Forecast tenant-supported rents before a zoned building is created. Off leaves construction to the game. Observe logs forecasts. Apply lets only the best project whose forecast rents repay its costs go ahead, one at a time and at most one per game day. Forecasts do not guarantee occupancy.",
            [settings.GetOptionLabelLocaleID(nameof(Settings.ConstructionIgnoresCitywideDemand))] = "Ignore the citywide demand bars",
            [settings.GetOptionDescLocaleID(nameof(Settings.ConstructionIgnoresCitywideDemand))] = "Only with the construction gate on Apply: let the game propose buildings even when its citywide demand bar is empty, and rely on the gate alone. Off keeps the game's demand bars as the pace of construction.",
            [settings.GetOptionLabelLocaleID(nameof(Settings.ConstructionCostPerCell))] = "Fallback construction cost per zoning cell",
            [settings.GetOptionDescLocaleID(nameof(Settings.ConstructionCostPerCell))] = "Planning assumption used when a building prefab has no positive construction cost. No money is withdrawn.",
            [settings.GetOptionLabelLocaleID(nameof(Settings.ConstructionPaybackDays))] = "Required payback horizon (game days)",
            [settings.GetOptionDescLocaleID(nameof(Settings.ConstructionPaybackDays))] = "Forecast rent after upkeep must repay construction within this horizon.",

            [settings.GetOptionLabelLocaleID(nameof(Settings.TravelTimeValuePerHour))] = "Estimated value of travel time (currency/hour)",
            [settings.GetOptionDescLocaleID(nameof(Settings.TravelTimeValuePerHour))] = "Shared by business retail forecasts. A preference, not a fare or cash debit.",
            [settings.GetOptionLabelLocaleID(nameof(Settings.TravelSpeedKph))] = "Estimated travel speed (km/h)",
            [settings.GetOptionDescLocaleID(nameof(Settings.TravelSpeedKph))] = "Shared straight-line estimate for construction home comparisons and retail forecasts. It does not prove road access.",
        };
        public void Unload() { }
    }
}
