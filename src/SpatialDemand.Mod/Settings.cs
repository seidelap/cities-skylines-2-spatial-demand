using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;

namespace SpatialDemand.Mod
{
    // For capabilities that only read and log: there is nothing to apply.
    public enum DiagnosticMode { Off, Observe }

    // One group per capability, each with its own mode. A setting is added with the
    // capability it controls, so nothing here promises behaviour that does not exist.
    [FileLocation("SpatialDemand")]
    [SettingsUIGroupOrder(SiteRecordsGroup)]
    [SettingsUIShowGroupName(SiteRecordsGroup)]
    public sealed class Settings : ModSetting
    {
        public const string Section = "Main";
        public const string SiteRecordsGroup = "SiteRecords";

        public Settings(IMod mod) : base(mod) { SetDefaults(); }

        [SettingsUISection(Section, SiteRecordsGroup)]
        public DiagnosticMode SiteRecords { get; set; }

        [SettingsUISection(Section, SiteRecordsGroup)]
        [SettingsUISlider(min = 100, max = 2000, step = 50)]
        public int NearbyRadiusMetres { get; set; }

        public override void SetDefaults()
        {
            SiteRecords = DiagnosticMode.Off;
            NearbyRadiusMetres = 500;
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
            [settings.GetOptionGroupLocaleID(Settings.SiteRecordsGroup)] = "Site records (diagnostic)",

            [settings.GetEnumValueLocaleID(DiagnosticMode.Off)] = "Off",
            [settings.GetEnumValueLocaleID(DiagnosticMode.Observe)] = "Observe (log only)",

            [settings.GetOptionLabelLocaleID(nameof(Settings.SiteRecords))] = "Site records",
            [settings.GetOptionDescLocaleID(nameof(Settings.SiteRecords))] = "Observe reads, about 16 times a game day, what stands on each street: space, tenants, space under construction and what the companies there earn and spend, and writes a summary to SpatialDemand.log. It never changes the game.",
            [settings.GetOptionLabelLocaleID(nameof(Settings.NearbyRadiusMetres))] = "Nearby radius (metres)",
            [settings.GetOptionDescLocaleID(nameof(Settings.NearbyRadiusMetres))] = "How far \"nearby\" reaches when site records are averaged. Nearer sites count for more.",
        };

        public void Unload() { }
    }
}
