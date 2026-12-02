using Game;
using Game.Buildings;
using Game.City;
using Game.Net;
using Game.Prefabs;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using ServiceCoverage = Game.Net.ServiceCoverage;
using Transform = Game.Objects.Transform;

namespace SpatialDemand.Mod
{
    // Shared read-only service: scores a real or proposed home for a household with the
    // game's own functions. The parts of the game's home score that change from one home
    // to another are service availability on the street and the apartment quality, which
    // the game weights by ten; commute and tax bonuses are the household's own and do not
    // change with the home, so they are left out of comparisons.
    //
    // A proposed building has no entity, so per-building factors (crime, garbage, mail,
    // utilities, and pollution at its position) are borrowed from a neighbour on the same
    // street, or taken as none where the street has no building yet.
    public partial class HomeScoreAdapter : GameSystemBase
    {
        public struct OptionQuality
        {
            public HouseholdFindPropertySystem.GenericApartmentQuality Quality;
            public float Service;
        }

        private GroundPollutionSystem groundPollution = null!;
        private AirPollutionSystem airPollution = null!;
        private NoisePollutionSystem noisePollution = null!;
        private TelecomCoverageSystem telecom = null!;
        private CitySystem city = null!;

        private ComponentLookup<BuildingPropertyData> buildingProperties;
        private ComponentLookup<BuildingData> buildingDatas;
        private ComponentLookup<SpawnableBuildingData> spawnableDatas;
        private ComponentLookup<CrimeProducer> crimes;
        private BufferLookup<ServiceCoverage> serviceCoverages;
        private ComponentLookup<Locked> locked;
        private ComponentLookup<ElectricityConsumer> electricity;
        private ComponentLookup<WaterConsumer> water;
        private ComponentLookup<GarbageProducer> garbage;
        private ComponentLookup<MailProducer> mail;
        private ComponentLookup<Transform> transforms;
        private ComponentLookup<Abandoned> abandoned;
        private BufferLookup<ResourceAvailability> availabilities;
        private NativeArray<GroundPollution> groundMap;
        private NativeArray<AirPollution> airMap;
        private NativeArray<NoisePollution> noiseMap;
        private CellMapData<TelecomCoverage> telecomMap;
        private Entity healthcare, park, education, telecomService, garbageService, police;
        private CitizenHappinessParameterData happiness;
        private GarbageParameterData garbageParameters;
        private bool ready;

        protected override void OnCreate()
        {
            base.OnCreate();
            groundPollution = World.GetOrCreateSystemManaged<GroundPollutionSystem>();
            airPollution = World.GetOrCreateSystemManaged<AirPollutionSystem>();
            noisePollution = World.GetOrCreateSystemManaged<NoisePollutionSystem>();
            telecom = World.GetOrCreateSystemManaged<TelecomCoverageSystem>();
            city = World.GetOrCreateSystemManaged<CitySystem>();
            Enabled = false;
        }

        protected override void OnUpdate() { }

        // Gathers the game's lookups, maps and parameters. Call once per pass, on the main
        // thread, after completing jobs. Returns false if the game is not ready.
        public bool Begin()
        {
            ready = false;
            var em = EntityManager;
            if (!TrySingleton(out HealthcareParameterData h) || !TrySingleton(out ParkParameterData p) ||
                !TrySingleton(out EducationParameterData e) || !TrySingleton(out TelecomParameterData t) ||
                !TrySingleton(out GarbageParameterData g) || !TrySingleton(out PoliceConfigurationData po) ||
                !TrySingleton(out CitizenHappinessParameterData c) || city.City == Entity.Null ||
                !em.HasBuffer<CityModifier>(city.City)) return false;
            healthcare = h.m_HealthcareServicePrefab; park = p.m_ParkServicePrefab; education = e.m_EducationServicePrefab;
            telecomService = t.m_TelecomServicePrefab; garbageService = g.m_GarbageServicePrefab; police = po.m_PoliceServicePrefab;
            happiness = c; garbageParameters = g;
            buildingProperties = GetComponentLookup<BuildingPropertyData>(true);
            buildingDatas = GetComponentLookup<BuildingData>(true);
            spawnableDatas = GetComponentLookup<SpawnableBuildingData>(true);
            crimes = GetComponentLookup<CrimeProducer>(true);
            serviceCoverages = GetBufferLookup<ServiceCoverage>(true);
            locked = GetComponentLookup<Locked>(true);
            electricity = GetComponentLookup<ElectricityConsumer>(true);
            water = GetComponentLookup<WaterConsumer>(true);
            garbage = GetComponentLookup<GarbageProducer>(true);
            mail = GetComponentLookup<MailProducer>(true);
            transforms = GetComponentLookup<Transform>(true);
            abandoned = GetComponentLookup<Abandoned>(true);
            availabilities = GetBufferLookup<ResourceAvailability>(true);
            groundMap = groundPollution.GetMap(true, out var d1); d1.Complete();
            airMap = airPollution.GetMap(true, out var d2); d2.Complete();
            noiseMap = noisePollution.GetMap(true, out var d3); d3.Complete();
            telecomMap = telecom.GetData(true, out var d4); d4.Complete();
            ready = true;
            return true;
        }

        private bool TrySingleton<T>(out T value) where T : unmanaged, IComponentData
        {
            var query = GetEntityQuery(ComponentType.ReadOnly<T>());
            if (query.IsEmptyIgnoreFilter) { value = default; return false; }
            value = query.GetSingleton<T>();
            return true;
        }

        // Quality of a home: of a real building (scoringBuilding = the building itself) or
        // of a proposal (scoringBuilding = a neighbour, or Entity.Null).
        public OptionQuality Quality(Entity scoringBuilding, Entity prefab, Building building)
        {
            if (!ready) return default;
            var modifiers = EntityManager.GetBuffer<CityModifier>(city.City, true);
            var quality = PropertyUtils.GetGenericApartmentQuality(scoringBuilding, prefab, ref building,
                ref buildingProperties, ref buildingDatas, ref spawnableDatas, ref crimes, ref serviceCoverages, ref locked,
                ref electricity, ref water, ref garbage, ref mail, ref transforms, ref abandoned,
                groundMap, airMap, noiseMap, telecomMap, modifiers, healthcare, park, education, telecomService,
                garbageService, police, happiness, garbageParameters);
            float service = PropertyUtils.GetServiceAvailability(building.m_RoadEdge, building.m_CurvePosition, availabilities);
            return new OptionQuality { Quality = quality, Service = service };
        }

        // The game's wellbeing for what a household's income leaves each person in a
        // day after its home is paid for. Call after Begin.
        public double ConsumptionWellbeing(double sparePerPerson) =>
            CitizenHappinessSystem.GetConsumptionHappiness((float)sparePerPerson, in happiness);

        // The varying part of the game's home score for a household of this make-up.
        public static double Score(OptionQuality option, int familySize, int children, int averageHappiness) =>
            option.Service + 10f * PropertyUtils.GetCachedApartmentQuality(System.Math.Max(1, familySize), children, averageHappiness, option.Quality);
    }
}
