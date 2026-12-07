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

    // How job choice asks the game for commute times: one search a trip, or one search a
    // person that reaches all their candidate workplaces at once.
    public enum TravelSearchMode { OnePerPerson, OnePerTrip }

    // One group per capability, each with its own mode, plus the shared estimates. Off
    // always means the game decides, as without the mod.
    [FileLocation("SpatialDemand")]
    [SettingsUITabOrder(Section, AdvancedSection)]
    [SettingsUIGroupOrder(BusinessGroup, LandValueGroup, ConstructionGroup, EntryGroup, ExitGroup, TradeGroup, JobsGroup, DisplayGroup, WagesGroup, SharedGroup, SiteRecordsGroup, CheckGroup)]
    [SettingsUIShowGroupName(BusinessGroup, LandValueGroup, ConstructionGroup, EntryGroup, ExitGroup, TradeGroup, JobsGroup, DisplayGroup, WagesGroup, SharedGroup, SiteRecordsGroup, CheckGroup)]
    public sealed class Settings : ModSetting
    {
        // The capability switches are on the first tab. The second holds the numbers
        // that tune them, the experimental capability and the diagnostics.
        public const string Section = "Main";
        public const string AdvancedSection = "Advanced";
        public const string BusinessGroup = "Business";
        public const string LandValueGroup = "LandValue";
        public const string ConstructionGroup = "Construction";
        public const string DisplayGroup = "Display";
        public const string SharedGroup = "Shared";
        public const string SiteRecordsGroup = "SiteRecords";
        public const string EntryGroup = "Entry";
        public const string TradeGroup = "Trade";
        public const string WagesGroup = "Wages";
        public const string ExitGroup = "Exit";
        public const string JobsGroup = "Jobs";
        public const string CheckGroup = "Check";

        public Settings(IMod mod) : base(mod) { SetDefaults(); }

        [SettingsUISection(Section, BusinessGroup)]
        public CapabilityMode BusinessSites { get; set; }
        [SettingsUISection(AdvancedSection, BusinessGroup)]
        [SettingsUISlider(min = 1, max = 16, step = 1)]
        public int BusinessPlacementsPerPass { get; set; }

        [SettingsUISection(Section, LandValueGroup)]
        public CapabilityMode MarketLandValue { get; set; }
        [SettingsUISection(Section, LandValueGroup)]
        public CapabilityMode HomeChoice { get; set; }
        [SettingsUISection(AdvancedSection, LandValueGroup)]
        [SettingsUISlider(min = 1, max = 20, step = 1)]
        public int LandValueStepPercent { get; set; }
        [SettingsUISection(AdvancedSection, LandValueGroup)]
        [SettingsUISlider(min = 50, max = 20000, step = 50)]
        public int LandValueMax { get; set; }
        [SettingsUISection(AdvancedSection, LandValueGroup)]
        [SettingsUISlider(min = 1, max = 16, step = 1)]
        public int LandValueChecksPerDay { get; set; }
        [SettingsUISection(AdvancedSection, LandValueGroup)]
        [SettingsUISlider(min = 0f, max = 3f, step = 0.1f, scalarMultiplier = 1f, unit = Game.UI.Unit.kFloatSingleFraction)]
        public float RankingWeight { get; set; }

        [SettingsUISection(Section, ConstructionGroup)]
        public CapabilityMode Construction { get; set; }
        [SettingsUISection(Section, ConstructionGroup)]
        public bool ConstructionIgnoresCitywideDemand { get; set; }

        [SettingsUISection(Section, DisplayGroup)]
        public DisplayMode DemandDisplay { get; set; }
        [SettingsUISection(Section, DisplayGroup)]
        public DisplayMode LocalDemandView { get; set; }

        [SettingsUISection(Section, EntryGroup)]
        public CapabilityMode CompanyEntry { get; set; }
        [SettingsUISection(AdvancedSection, EntryGroup)]
        [SettingsUISlider(min = 0.05f, max = 2f, step = 0.05f, scalarMultiplier = 1f, unit = Game.UI.Unit.kFloatTwoFractions)]
        public float EntryVacantDays { get; set; }
        [SettingsUISection(AdvancedSection, EntryGroup)]
        [SettingsUISlider(min = 1, max = 16, step = 1)]
        public int EntriesPerDay { get; set; }

        [SettingsUISection(Section, ExitGroup)]
        public CapabilityMode CompanyExit { get; set; }

        [SettingsUISection(Section, JobsGroup)]
        public CapabilityMode JobChoice { get; set; }
        [SettingsUISection(AdvancedSection, JobsGroup)]
        [SettingsUISlider(min = 0f, max = 2f, step = 0.05f, scalarMultiplier = 1f, unit = Game.UI.Unit.kFloatTwoFractions)]
        public float CommuteValueShare { get; set; }
        [SettingsUISection(AdvancedSection, JobsGroup)]
        public bool ViaSurvey { get; set; }
        [SettingsUISection(AdvancedSection, JobsGroup)]
        public TravelSearchMode TravelSearch { get; set; }
        [SettingsUISection(AdvancedSection, JobsGroup)]
        public bool TravelAnyHour { get; set; }
        [SettingsUISection(AdvancedSection, JobsGroup)]
        public bool TravelAlwaysSecondSearch { get; set; }

        [SettingsUISection(Section, TradeGroup)]
        public CapabilityMode TradePrices { get; set; }
        [SettingsUISection(AdvancedSection, TradeGroup)]
        [SettingsUISlider(min = 5, max = 60, step = 5)]
        public int TradeDepthPercent { get; set; }
        [SettingsUISection(AdvancedSection, TradeGroup)]
        [SettingsUISlider(min = 1000, max = 200000, step = 1000)]
        public int TradeHalfVolume { get; set; }

        [SettingsUISection(AdvancedSection, WagesGroup)]
        public CapabilityMode LocalWages { get; set; }
        [SettingsUISection(AdvancedSection, WagesGroup)]
        [SettingsUISlider(min = 1, max = 10, step = 1)]
        public int WageStepPercent { get; set; }
        [SettingsUISection(AdvancedSection, WagesGroup)]
        [SettingsUISlider(min = 10, max = 100, step = 5)]
        public int WageMaxPercent { get; set; }
        [SettingsUISection(AdvancedSection, WagesGroup)]
        [SettingsUISlider(min = 1, max = 16, step = 1)]
        public int WageChecksPerDay { get; set; }

        [SettingsUISection(AdvancedSection, SharedGroup)]
        [SettingsUISlider(min = 100, max = 2000, step = 50)]
        public int NearbyRadiusMetres { get; set; }
        [SettingsUISection(AdvancedSection, SharedGroup)]
        [SettingsUISlider(min = 0.25f, max = 4f, step = 0.25f, scalarMultiplier = 1f, unit = Game.UI.Unit.kFloatTwoFractions)]
        public float SeekerWindowDays { get; set; }
        [SettingsUISection(AdvancedSection, SharedGroup)]
        [SettingsUISlider(min = 0f, max = 100f, step = 1f, scalarMultiplier = 1f)]
        public float FloorLandValue { get; set; }

        [SettingsUISection(AdvancedSection, SiteRecordsGroup)]
        public DiagnosticMode SiteRecords { get; set; }

        [SettingsUISection(AdvancedSection, CheckGroup)]
        public DiagnosticMode PredictionCheck { get; set; }

        public override void SetDefaults()
        {
            BusinessSites = CapabilityMode.Off;
            BusinessPlacementsPerPass = 4;
            MarketLandValue = CapabilityMode.Off;
            HomeChoice = CapabilityMode.Off;
            LandValueStepPercent = 5;
            LandValueMax = 10000;
            LandValueChecksPerDay = 1;
            RankingWeight = 1f;
            Construction = CapabilityMode.Off;
            ConstructionIgnoresCitywideDemand = false;
            DemandDisplay = DisplayMode.Off;
            LocalDemandView = DisplayMode.Off;
            NearbyRadiusMetres = 500;
            SeekerWindowDays = 1f;
            FloorLandValue = 0f;
            SiteRecords = DiagnosticMode.Off;
            CompanyEntry = CapabilityMode.Off;
            EntryVacantDays = 0.25f;
            EntriesPerDay = 4;
            CompanyExit = CapabilityMode.Off;
            JobChoice = CapabilityMode.Off;
            CommuteValueShare = 0.5f;
            ViaSurvey = false;
            TravelSearch = TravelSearchMode.OnePerPerson;
            TravelAnyHour = false;
            TravelAlwaysSecondSearch = false;
            TradePrices = CapabilityMode.Off;
            TradeDepthPercent = 30;
            TradeHalfVolume = 20000;
            LocalWages = CapabilityMode.Off;
            WageStepPercent = 2;
            WageMaxPercent = 50;
            WageChecksPerDay = 1;
            PredictionCheck = DiagnosticMode.Off;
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
                [s.GetOptionTabLocaleID(Settings.AdvancedSection)] = "Advanced",
                [s.GetOptionGroupLocaleID(Settings.BusinessGroup)] = "Business type by site",
                [s.GetOptionGroupLocaleID(Settings.LandValueGroup)] = "Market land value and rents",
                [s.GetOptionGroupLocaleID(Settings.ConstructionGroup)] = "Construction by fill price",
                [s.GetOptionGroupLocaleID(Settings.DisplayGroup)] = "Demand display",
                [s.GetOptionGroupLocaleID(Settings.SharedGroup)] = "Shared estimates",
                [s.GetOptionGroupLocaleID(Settings.EntryGroup)] = "Site-led company entry",
                [s.GetOptionGroupLocaleID(Settings.TradeGroup)] = "Outside trade prices",
                [s.GetOptionGroupLocaleID(Settings.ExitGroup)] = "Business move-out by fit",
                [s.GetOptionGroupLocaleID(Settings.JobsGroup)] = "Job choice by pay and commute",
                [s.GetOptionGroupLocaleID(Settings.WagesGroup)] = "Local wages (experimental)",
                [s.GetOptionGroupLocaleID(Settings.SiteRecordsGroup)] = "Site records (diagnostic)",
                [s.GetOptionGroupLocaleID(Settings.CheckGroup)] = "Predictions against results (diagnostic)",

                [s.GetEnumValueLocaleID(CapabilityMode.Off)] = "Off (game decides)",
                [s.GetEnumValueLocaleID(CapabilityMode.Observe)] = "Observe (log only)",
                [s.GetEnumValueLocaleID(CapabilityMode.Apply)] = "Apply",
                [s.GetEnumValueLocaleID(DiagnosticMode.Off)] = "Off",
                [s.GetEnumValueLocaleID(DiagnosticMode.Observe)] = "Observe (log only)",
                [s.GetEnumValueLocaleID(DisplayMode.Off)] = "Off",
                [s.GetEnumValueLocaleID(DisplayMode.On)] = "On",

                [Label(nameof(Settings.BusinessSites))] = "Business type by site",
                [Desc(nameof(Settings.BusinessSites))] = "Places companies looking for premises at the site where they would have most money left, by the rules the game settles their accounts with and the staff they could expect there. A company with no site that pays is left to the game; with market land value also on Apply it is turned away instead, since rents there fall to meet what businesses can pay. Observe logs the choice beside the game's. Apply submits the rent request.",
                [Label(nameof(Settings.BusinessPlacementsPerPass))] = "Placements per pass",
                [Desc(nameof(Settings.BusinessPlacementsPerPass))] = "The most companies placed in one pass of each sector (every 16 simulation frames).",

                [Label(nameof(Settings.MarketLandValue))] = "Market land value",
                [Desc(nameof(Settings.MarketLandValue))] = "Each street's land value moves with the units on it. An empty unit pulls it down, and so does a tenant that can no longer cover the rent. Homes are priced by an auction among the city's households, residents included: each takes the home street worth most to it (the game's home score, and wellbeing from what its income leaves after rent, bills and the commute), and a street wanted by more households than it has homes goes up until it is not. A company that would move in pulls its street up, counted against a single unit there. All rents on the street follow through the game's own rent formula. Apply also makes contested streets rank first for new buildings. Off hands land value and the ranking back to the game.",
                [Label(nameof(Settings.HomeChoice))] = "Home choice by score, rent and commute",
                [Desc(nameof(Settings.HomeChoice))] = "A household with a home that starts looking compares every free home, the one it has, and leaving the city by the same figure the market land value auction prices homes by: the game's home score plus wellbeing from what its income leaves after rent, the home's bills and every worker's commute (from the game's own route searches, time counted as money). A cheaper home otherwise the same is always preferred. Apply moves the household, or has it leave, in place of the game's own search.",
                [Label(nameof(Settings.LandValueStepPercent))] = "Step size (percent)",
                [Desc(nameof(Settings.LandValueStepPercent))] = "How far land value moves in one daily step. Small steps avoid pricing sitting tenants out.",
                [Label(nameof(Settings.LandValueMax))] = "Highest land value",
                [Desc(nameof(Settings.LandValueMax))] = "The upper bound for market land value.",
                [Label(nameof(Settings.LandValueChecksPerDay))] = "Checks per game day",
                [Desc(nameof(Settings.LandValueChecksPerDay))] = "How often each street is checked and may step. One is the intended pace; more makes values move faster, for testing.",
                [Label(nameof(Settings.RankingWeight))] = "Lot-ranking weight",
                [Desc(nameof(Settings.RankingWeight))] = "How strongly residential and industrial lots on valuable streets rank first for new buildings while market land value is applied, as a multiple of the game's own weight. Commercial is set to zero.",

                [Label(nameof(Settings.Construction))] = "Construction by fill price",
                [Desc(nameof(Settings.Construction))] = "Judges each building the game proposes by the highest rent at which it would fill, counting what is already being built. Apply cancels proposals whose fill price does not cover the rent the building would be charged: the street's rent as it stands, or the rent on floor-value land where market land value is applied and the street has no tenants yet, since the value there falls to meet it.",
                [Label(nameof(Settings.ConstructionIgnoresCitywideDemand))] = "Ignore the citywide demand bars",
                [Desc(nameof(Settings.ConstructionIgnoresCitywideDemand))] = "Only with construction on Apply: let the game propose buildings even when its demand bar is empty, so the fill price alone decides.",

                [Label(nameof(Settings.DemandDisplay))] = "Demand display",
                [Desc(nameof(Settings.DemandDisplay))] = "On: the zoning demand bars show the share of recently proposed buildings of each type that would fill at a profitable rent. Only the bars change; the game's own demand figures are untouched.",

                [Label(nameof(Settings.LocalDemandView))] = "Local demand map view",
                [Desc(nameof(Settings.LocalDemandView))] = "On: adds a \"Local demand\" view to the game's info views. It colours streets by vacancy, by where market land value last stepped (needs market land value on Observe or Apply), or by local wage premium (needs local wages on Observe or Apply). It only changes street colours while that view is open. Takes effect when the game is next started.",

                ["Infoviews.INFOVIEW[SpatialDemandLocalDemand]"] = "Local demand",
                ["Infoviews.INFOVIEW_DESCRIPTION[SpatialDemandLocalDemand]"] = "Streets coloured by vacancy, rent pressure or local wage premium, from the Spatial Demand mod.",
                ["Infoviews.INFOMODE[SpatialDemandVacancy]"] = "Vacancy (empty homes and premises)",
                ["Infoviews.INFOMODE[SpatialDemandRentPressure]"] = "Rent pressure (land value falling to rising)",
                ["Infoviews.INFOMODE[SpatialDemandWagePremium]"] = "Local wage premium (below to above citywide)",

                [Label(nameof(Settings.CompanyEntry))] = "Site-led company entry",
                [Desc(nameof(Settings.CompanyEntry))] = "A premise that has stood empty calls for the business type that would do best there, among the types the city already has, even when the game has no citywide demand for it. Apply creates that company and rents it the premise.",
                [Label(nameof(Settings.CompanyExit))] = "Business move-out by fit",
                [Desc(nameof(Settings.CompanyExit))] = "In place of the game's fixed limit, a company leaves once its money and stock have stayed below a year of the profit it is expected to make or has made, whichever is more, for a quarter day. That year shrinks by how poor a fit the company is against the best type the city has that could be there; one not expected to make money, not recently making money and with no money left goes. Its premises go on the market. Companies the mod cannot quote keep the game's own limit. Apply switches the game's own rule off.",
                [Label(nameof(Settings.JobChoice))] = "Job choice by pay and commute",
                [Desc(nameof(Settings.JobChoice))] = "People compare the jobs open to them nearby, the one they have, and not working, by what the household would have left a day: wage after tax, any local wage premium, their share of the company's payout to its staff, and the time spent commuting counted as money. Applies to the game's own job search and to a sweep of people already in work.",
                [Label(nameof(Settings.TravelSearch))] = "How commute times are searched",
                [Desc(nameof(Settings.TravelSearch))] = "One search a person reaches all the workplaces they compare at once; one search a trip asks for each home and workplace pair on its own (slower, kept to compare).",
                [s.GetEnumValueLocaleID(TravelSearchMode.OnePerPerson)] = "One search a person",
                [s.GetEnumValueLocaleID(TravelSearchMode.OnePerTrip)] = "One search a trip",
                [Label(nameof(Settings.TravelAnyHour))] = "Search commute times at any hour (for testing)",
                [Desc(nameof(Settings.TravelAnyHour))] = "Normally commute times are searched only in the morning rush, so that all are timed on the same traffic. This sends searches at any hour instead, for testing.",
                [Label(nameof(Settings.TravelAlwaysSecondSearch))] = "Always time the first search's places again (for testing)",
                [Desc(nameof(Settings.TravelAlwaysSecondSearch))] = "Normally a second commute search is made only when a job not yet timed could still win. This makes one for everyone, timing the first search's places again, to measure how much their times change between the two searches and how often that changes the choice.",
                [Label(nameof(Settings.ViaSurvey))] = "Measure how well via points would give commute times",
                [Desc(nameof(Settings.ViaSurvey))] = "A measurement only. Once after each load it compares commute times through a few chosen streets with direct route searches and writes the result to the mod's log.",
                [Label(nameof(Settings.CommuteValueShare))] = "Commute time, as a share of hourly pay",
                [Desc(nameof(Settings.CommuteValueShare))] = "What an hour of commuting costs a worker, as a share of what an hour of the job pays. 0.5 is a common figure in transport studies.",
                [Label(nameof(Settings.EntryVacantDays))] = "Empty for (game days)",
                [Desc(nameof(Settings.EntryVacantDays))] = "How long a premise must stand empty before it calls for a business, so the game's own entry gets the first chance.",
                [Label(nameof(Settings.EntriesPerDay))] = "Most companies per game day",
                [Desc(nameof(Settings.EntriesPerDay))] = "The most companies created this way in one game day.",

                [Label(nameof(Settings.TradePrices))] = "Outside trade prices with depth",
                [Desc(nameof(Settings.TradePrices))] = "A product the city exports heavily drifts cheaper, and one it imports heavily drifts dearer, instead of one price at any quantity. Every price in the game follows. Off restores the original prices.",
                [Label(nameof(Settings.TradeDepthPercent))] = "Depth (percent)",
                [Desc(nameof(Settings.TradeDepthPercent))] = "The furthest a price can move from its original, for very large trade.",
                [Label(nameof(Settings.TradeHalfVolume))] = "Half-depth trade volume",
                [Desc(nameof(Settings.TradeHalfVolume))] = "The net trade in a product, in the game's running units, at which its price has moved half the depth.",

                [Label(nameof(Settings.LocalWages))] = "Local wages",
                [Desc(nameof(Settings.LocalWages))] = "Experimental. Each workplace pays a premium on the citywide wage that rises while it has jobs it cannot fill from people living nearby, and falls while many nearby are out of work. Paid as money from company to workers. The game's job search does not look at pay, so on Apply the premium draws nobody: it runs to its highest where jobs stay open and to its lowest, a pay cut, where people nearby are out of work. Observe shows where labour is short without paying anything.",
                [Label(nameof(Settings.WageStepPercent))] = "Step (percent)",
                [Desc(nameof(Settings.WageStepPercent))] = "How far a workplace's premium moves at one check.",
                [Label(nameof(Settings.WageMaxPercent))] = "Highest premium (percent)",
                [Desc(nameof(Settings.WageMaxPercent))] = "The upper bound for the premium; the lower bound is minus 40 percent of this.",
                [Label(nameof(Settings.WageChecksPerDay))] = "Checks per game day",
                [Desc(nameof(Settings.WageChecksPerDay))] = "How often premiums step and are paid. One is the intended pace; more is for testing.",

                [Label(nameof(Settings.NearbyRadiusMetres))] = "Nearby radius (metres)",
                [Desc(nameof(Settings.NearbyRadiusMetres))] = "How far \"nearby\" reaches for sales, costs and households. Nearer sites count for more.",
                [Label(nameof(Settings.SeekerWindowDays))] = "Home seeker window (game days)",
                [Desc(nameof(Settings.SeekerWindowDays))] = "How long a household that looked for a home is remembered for the move-in projection, including households that left without one.",
                [Label(nameof(Settings.FloorLandValue))] = "Floor land value",
                [Desc(nameof(Settings.FloorLandValue))] = "A new building must fill at least at the rent it would charge on land of this value. Zero uses the game's baseline land value.",

                [Label(nameof(Settings.SiteRecords))] = "Site records",
                [Label(nameof(Settings.PredictionCheck))] = "Prediction check",
                [Desc(nameof(Settings.PredictionCheck))] = "Observe measures each company's money in and out and, four times a game day, writes it to SpatialDemand.log beside what the quote's rules predict; follows companies the mod placed and buildings the construction gate judged; and compares the move-in projection with where households moved. It reads company money every simulation frame, which costs frame time, so it is for testing. It never changes the game.",
                [Desc(nameof(Settings.SiteRecords))] = "Observe reads, about 16 times a game day, what stands on each street: space, tenants, space under construction and what the companies there earn and spend, and writes a summary to SpatialDemand.log. It never changes the game.",
            };
        }

        public void Unload() { }
    }
}
