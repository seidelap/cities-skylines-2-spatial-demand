using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using SpatialDemand.Core;

namespace SpatialDemand.Mod
{
    // For capabilities that only read and log: there is nothing to apply.
    public enum DiagnosticMode { Off, Observe }

    // One group per capability, each with its own mode, plus the shared estimates. Off
    // always means the game decides, as without the mod.
    [FileLocation("SpatialDemand")]
    [SettingsUIGroupOrder(BusinessGroup, LandValueGroup, ConstructionGroup, DisplayGroup, SharedGroup, SiteRecordsGroup)]
    [SettingsUIShowGroupName(BusinessGroup, LandValueGroup, ConstructionGroup, DisplayGroup, SharedGroup, SiteRecordsGroup)]
    public sealed class Settings : ModSetting
    {
        public const string Section = "Main";
        public const string BusinessGroup = "Business";
        public const string LandValueGroup = "LandValue";
        public const string ConstructionGroup = "Construction";
        public const string DisplayGroup = "Display";
        public const string SharedGroup = "Shared";
        public const string SiteRecordsGroup = "SiteRecords";

        public Settings(IMod mod) : base(mod) { SetDefaults(); }

        [SettingsUISection(Section, BusinessGroup)]
        public CapabilityMode BusinessSites { get; set; }
        [SettingsUISection(Section, BusinessGroup)]
        [SettingsUISlider(min = 1, max = 16, step = 1)]
        public int BusinessPlacementsPerPass { get; set; }

        [SettingsUISection(Section, LandValueGroup)]
        public CapabilityMode MarketLandValue { get; set; }
        [SettingsUISection(Section, LandValueGroup)]
        [SettingsUISlider(min = 1, max = 20, step = 1)]
        public int LandValueStepPercent { get; set; }
        [SettingsUISection(Section, LandValueGroup)]
        [SettingsUISlider(min = 50, max = 1000, step = 10)]
        public int LandValueMax { get; set; }
        [SettingsUISection(Section, LandValueGroup)]
        [SettingsUISlider(min = 1, max = 16, step = 1)]
        public int LandValueChecksPerDay { get; set; }
        [SettingsUISection(Section, LandValueGroup)]
        [SettingsUISlider(min = 0f, max = 3f, step = 0.1f, scalarMultiplier = 1f, unit = Game.UI.Unit.kFloatSingleFraction)]
        public float RankingWeight { get; set; }

        [SettingsUISection(Section, ConstructionGroup)]
        public CapabilityMode Construction { get; set; }
        [SettingsUISection(Section, ConstructionGroup)]
        public bool ConstructionIgnoresCitywideDemand { get; set; }

        [SettingsUISection(Section, DisplayGroup)]
        public DisplayMode DemandDisplay { get; set; }

        [SettingsUISection(Section, SharedGroup)]
        [SettingsUISlider(min = 100, max = 2000, step = 50)]
        public int NearbyRadiusMetres { get; set; }
        [SettingsUISection(Section, SharedGroup)]
        [SettingsUISlider(min = 0.25f, max = 4f, step = 0.25f, scalarMultiplier = 1f, unit = Game.UI.Unit.kFloatTwoFractions)]
        public float SeekerWindowDays { get; set; }
        [SettingsUISection(Section, SharedGroup)]
        [SettingsUISlider(min = 0f, max = 100f, step = 1f, scalarMultiplier = 1f)]
        public float FloorLandValue { get; set; }

        [SettingsUISection(Section, SiteRecordsGroup)]
        public DiagnosticMode SiteRecords { get; set; }

        public override void SetDefaults()
        {
            BusinessSites = CapabilityMode.Off;
            BusinessPlacementsPerPass = 4;
            MarketLandValue = CapabilityMode.Off;
            LandValueStepPercent = 5;
            LandValueMax = 300;
            LandValueChecksPerDay = 1;
            RankingWeight = 1f;
            Construction = CapabilityMode.Off;
            ConstructionIgnoresCitywideDemand = false;
            DemandDisplay = DisplayMode.Off;
            NearbyRadiusMetres = 500;
            SeekerWindowDays = 1f;
            FloorLandValue = 0f;
            SiteRecords = DiagnosticMode.Off;
        }
    }

    public sealed class Locale : IDictionarySource
    {
        private readonly Settings settings;
        public Locale(Settings settings) { this.settings = settings; }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors,
            Dictionary<string, int> indexCounts)
        {
            var s = settings;
            string Label(string name) => s.GetOptionLabelLocaleID(name);
            string Desc(string name) => s.GetOptionDescLocaleID(name);
            return new Dictionary<string, string>
            {
                [s.GetSettingsLocaleID()] = "Spatial Demand",
                [s.GetOptionTabLocaleID(Settings.Section)] = "Main",
                [s.GetOptionGroupLocaleID(Settings.BusinessGroup)] = "Business type by site",
                [s.GetOptionGroupLocaleID(Settings.LandValueGroup)] = "Market land value and rents",
                [s.GetOptionGroupLocaleID(Settings.ConstructionGroup)] = "Construction by fill price",
                [s.GetOptionGroupLocaleID(Settings.DisplayGroup)] = "Demand display",
                [s.GetOptionGroupLocaleID(Settings.SharedGroup)] = "Shared estimates",
                [s.GetOptionGroupLocaleID(Settings.SiteRecordsGroup)] = "Site records (diagnostic)",

                [s.GetEnumValueLocaleID(CapabilityMode.Off)] = "Off (game decides)",
                [s.GetEnumValueLocaleID(CapabilityMode.Observe)] = "Observe (log only)",
                [s.GetEnumValueLocaleID(CapabilityMode.Apply)] = "Apply",
                [s.GetEnumValueLocaleID(DiagnosticMode.Off)] = "Off",
                [s.GetEnumValueLocaleID(DiagnosticMode.Observe)] = "Observe (log only)",
                [s.GetEnumValueLocaleID(DisplayMode.Off)] = "Off (game's bars)",
                [s.GetEnumValueLocaleID(DisplayMode.On)] = "On (local demand)",

                [Label(nameof(Settings.BusinessSites))] = "Business type by site",
                [Desc(nameof(Settings.BusinessSites))] = "Places companies looking for premises at the site where they would earn the most: sales near the site, less delivered inputs, wages and rent. Companies with no profitable site are left to the game. Observe logs the choice beside the game's. Apply submits the rent request.",
                [Label(nameof(Settings.BusinessPlacementsPerPass))] = "Placements per pass",
                [Desc(nameof(Settings.BusinessPlacementsPerPass))] = "The most companies placed in one pass of each sector (every 16 simulation frames).",

                [Label(nameof(Settings.MarketLandValue))] = "Market land value",
                [Desc(nameof(Settings.MarketLandValue))] = "Each street's land value steps down about once a game day while units there sit empty, and up while the street is full and one more unit would fill at a higher rent. All rents on the street follow through the game's own rent formula. Apply also makes contested streets rank first for new buildings. Off hands land value and the ranking back to the game.",
                [Label(nameof(Settings.LandValueStepPercent))] = "Step size (percent)",
                [Desc(nameof(Settings.LandValueStepPercent))] = "How far land value moves in one daily step. Small steps avoid pricing sitting tenants out.",
                [Label(nameof(Settings.LandValueMax))] = "Highest land value",
                [Desc(nameof(Settings.LandValueMax))] = "The upper bound for market land value.",
                [Label(nameof(Settings.LandValueChecksPerDay))] = "Checks per game day",
                [Desc(nameof(Settings.LandValueChecksPerDay))] = "How often each street is checked and may step. One is the intended pace; more makes values move faster, for testing.",
                [Label(nameof(Settings.RankingWeight))] = "Lot-ranking weight",
                [Desc(nameof(Settings.RankingWeight))] = "How strongly residential and industrial lots on valuable streets rank first for new buildings while market land value is applied, as a multiple of the game's own weight. Commercial is set to zero.",

                [Label(nameof(Settings.Construction))] = "Construction by fill price",
                [Desc(nameof(Settings.Construction))] = "Judges each building the game proposes by the highest rent at which it would fill, counting what is already being built. Apply cancels proposals whose fill price does not cover the rent on floor-value land.",
                [Label(nameof(Settings.ConstructionIgnoresCitywideDemand))] = "Ignore the citywide demand bars",
                [Desc(nameof(Settings.ConstructionIgnoresCitywideDemand))] = "Only with construction on Apply: let the game propose buildings even when its demand bar is empty, so the fill price alone decides.",

                [Label(nameof(Settings.DemandDisplay))] = "Demand display",
                [Desc(nameof(Settings.DemandDisplay))] = "On: the zoning demand bars show the share of recently proposed buildings of each type that would fill at a profitable rent. Only the bars change; the game's own demand figures are untouched.",

                [Label(nameof(Settings.NearbyRadiusMetres))] = "Nearby radius (metres)",
                [Desc(nameof(Settings.NearbyRadiusMetres))] = "How far \"nearby\" reaches for sales, costs and households. Nearer sites count for more.",
                [Label(nameof(Settings.SeekerWindowDays))] = "Home seeker window (game days)",
                [Desc(nameof(Settings.SeekerWindowDays))] = "How long a household that looked for a home is remembered for the move-in projection, including households that left without one.",
                [Label(nameof(Settings.FloorLandValue))] = "Floor land value",
                [Desc(nameof(Settings.FloorLandValue))] = "A new building must fill at least at the rent it would charge on land of this value. Zero uses the game's baseline land value.",

                [Label(nameof(Settings.SiteRecords))] = "Site records",
                [Desc(nameof(Settings.SiteRecords))] = "Observe reads, about 16 times a game day, what stands on each street: space, tenants, space under construction and what the companies there earn and spend, and writes a summary to SpatialDemand.log. It never changes the game.",
            };
        }

        public void Unload() { }
    }
}
