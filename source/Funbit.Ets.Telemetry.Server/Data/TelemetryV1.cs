using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Funbit.Ets.Telemetry.Server.Data
{
    // Top-level REST v1 payload
    public class TelemetryV1
    {
        public int ServerVersion { get; set; } = Helpers.CloudConfig.ProtocolVersion;
        public string ServerAppVersion { get; set; } = AppVersion;
        public GameV1 Game { get; set; }
        public TruckV1 Truck { get; set; }
        public List<TrailerV1> Trailers { get; set; }
        public JobV1 Job { get; set; }
        public CarJobV1 CarJob { get; set; }
        public BusJobV1 BusJob { get; set; }
        public NavigationV1 Navigation { get; set; }
        public GameplayV1 Gameplay { get; set; }
        public TruckersMpV1 TruckersMp { get; set; }
        public SaveV1 Save { get; set; }
        public JObject Config { get; set; }
        public LogV1 Log { get; set; }
        public JObject Modules { get; set; }
        public Dictionary<string, FileLinesV1> Files { get; set; }
        public EventsV1 Events { get; set; }
        public InfotainmentV1 Infotainment { get; set; }

        static readonly string AppVersion = typeof(TelemetryV1).Assembly.GetName().Version.ToString(3);
    }

    public class EventsV1
    {
        public long Session { get; set; }
        public long Now { get; set; }
        public List<EventEntryV1> Entries { get; set; }
    }

    public class EventEntryV1
    {
        public uint Seq { get; set; }
        public string Kind { get; set; }
        public long Utc { get; set; }
        public uint GameTime { get; set; }
        public double X { get; set; }
        public double Z { get; set; }
        public JObject Attributes { get; set; }
    }

    public class InfotainmentV1
    {
        public uint Status { get; set; }
        public uint StatusSerial { get; set; }
        public uint Page { get; set; }
        public uint Pages { get; set; }
        public uint TruckConfigCount { get; set; }
        public uint PressCount { get; set; }
        public uint RequestAck { get; set; }
        public uint RequestResult { get; set; }
    }

    public class SaveV1
    {
        public long Now { get; set; }
        public string Profile { get; set; }
        public QuickSaveV1 QuickSave { get; set; }
        public SaveReadV1 Read { get; set; }
        public SaveFailedReadV1 FailedRead { get; set; }
    }

    public class QuickSaveV1
    {
        public uint Counter { get; set; }
        public uint PressRequest { get; set; }
        public uint PressAck { get; set; }
        public uint PressCount { get; set; }
        public bool InputActive { get; set; }
    }

    public class SaveReadV1
    {
        public int Id { get; set; }
        public string Slot { get; set; }
        public long Time { get; set; }
        public JObject Values { get; set; }
        public SaveDecodeV1 Decode { get; set; }
    }

    public class SaveDecodeV1
    {
        public List<SaveUnknownTypeV1> UnknownTypes { get; set; }
        public int SkippedBytes { get; set; }
        public int SkippedSpans { get; set; }
    }

    public class SaveUnknownTypeV1
    {
        public string Type { get; set; }
        public string Unit { get; set; }
        public string Field { get; set; }
        public string ReadAs { get; set; }
    }

    public class SaveFailedReadV1
    {
        public string Slot { get; set; }
        public long Time { get; set; }
        public string Error { get; set; }
    }

    public class LogV1
    {
        public int Session { get; set; }
        public int Next { get; set; }
        public List<string> Lines { get; set; }
        public bool More { get; set; }
    }

    public class FileLinesV1
    {
        public int Session { get; set; }
        public int Next { get; set; }
        public List<string> Lines { get; set; }
        public bool More { get; set; }
        public bool Exists { get; set; }
    }

    public class TruckersMpV1
    {
        public long AgeMs { get; set; }
        public bool Connected { get; set; }
        public bool Faulted { get; set; }
        public ulong ServerId { get; set; }
        public ulong AccountId { get; set; }
        public ulong CompanyId { get; set; }
    }

    public class GameV1
    {
        public bool Connected { get; set; }
        public string GameName { get; set; }
        public DateTime Time { get; set; }
        public bool Paused { get; set; }
        public string Version { get; set; }
        public string GameProductVersion { get; set; }
        public string TelemetryPluginVersion { get; set; }
        public float TimeScale { get; set; }
        public DateTime NextRestStopTime { get; set; }
        public DateTime? MandatoryBreakTime { get; set; }
        public long MultiplayerTimeOffset { get; set; }
    }

    public class TruckV1
    {
        public string Id { get; set; }
        public string Make { get; set; }
        public string Model { get; set; }
        public string LicensePlate { get; set; }
        public string LicensePlateCountryId { get; set; }
        public string LicensePlateCountry { get; set; }

        public float Speed { get; set; }            // km/h
        public bool CruiseControlOn { get; set; }
        public float CruiseControlSpeed { get; set; } // km/h
        public float Odometer { get; set; }         // km

        public int Gear { get; set; }
        public int DisplayedGear { get; set; }
        public int ForwardGears { get; set; }
        public int ReverseGears { get; set; }
        public float EngineRpm { get; set; }
        public float EngineRpmMax { get; set; }

        public float Fuel { get; set; }
        public float FuelCapacity { get; set; }
        public float FuelAverageConsumption { get; set; }
        public float FuelRange { get; set; }

        public float WearEngine { get; set; }
        public float WearTransmission { get; set; }
        public float WearCabin { get; set; }
        public float WearChassis { get; set; }
        public float WearWheels { get; set; }

        // Input values
        public float UserSteer { get; set; }
        public float UserThrottle { get; set; }
        public float UserBrake { get; set; }
        public float UserClutch { get; set; }
        public float GameSteer { get; set; }
        public float GameThrottle { get; set; }
        public float GameBrake { get; set; }
        public float GameClutch { get; set; }

        public int RetarderBrake { get; set; }
        public int RetarderStepCount { get; set; }
        public int ShifterSlot { get; set; }
        public string ShifterType { get; set; }

        public bool EngineOn { get; set; }
        public bool ElectricOn { get; set; }
        public bool WipersOn { get; set; }
        public bool ParkBrakeOn { get; set; }
        public bool MotorBrakeOn { get; set; }

        public float AirPressure { get; set; }
        public bool AirPressureWarningOn { get; set; }
        public float AirPressureWarningValue { get; set; }
        public bool AirPressureEmergencyOn { get; set; }
        public float AirPressureEmergencyValue { get; set; }
        public float BrakeTemperature { get; set; }
        public float Adblue { get; set; }
        public float AdblueCapacity { get; set; }
        public float OilTemperature { get; set; }
        public float OilPressure { get; set; }
        public bool OilPressureWarningOn { get; set; }
        public float OilPressureWarningValue { get; set; }
        public float WaterTemperature { get; set; }
        public bool WaterTemperatureWarningOn { get; set; }
        public float WaterTemperatureWarningValue { get; set; }
        public float BatteryVoltage { get; set; }
        public bool BatteryVoltageWarningOn { get; set; }
        public float BatteryVoltageWarningValue { get; set; }

        public float LightsDashboardValue { get; set; }
        public bool LightsDashboardOn { get; set; }
        public bool BlinkerLeftActive { get; set; }
        public bool BlinkerRightActive { get; set; }
        public bool BlinkerLeftOn { get; set; }
        public bool BlinkerRightOn { get; set; }
        public bool LightsParkingOn { get; set; }
        public bool LightsBeamLowOn { get; set; }
        public bool LightsBeamHighOn { get; set; }
        public bool LightsAuxFrontOn { get; set; }
        public bool LightsAuxRoofOn { get; set; }
        public bool LightsBeaconOn { get; set; }
        public bool LightsBrakeOn { get; set; }
        public bool LightsReverseOn { get; set; }

        public PlacementV1 Placement { get; set; }
        public Vector3V1 Acceleration { get; set; }
        public Vector3V1 Head { get; set; }
        public Vector3V1 Cabin { get; set; }
        public Vector3V1 Hook { get; set; }
    }

    public class TrailerV1
    {
        public bool Attached { get; set; }
        public string Id { get; set; }
        public string Name { get; set; }
        public string BrandId { get; set; }
        public string Brand { get; set; }
        public string LicensePlate { get; set; }
        public string LicensePlateCountryId { get; set; }
        public string LicensePlateCountry { get; set; }
        public float WearChassis { get; set; }
        public float WearWheels { get; set; }
        public float WearBody { get; set; }
        public float CargoDamage { get; set; }
        public PlacementV1 Placement { get; set; }
    }

    public class JobV1
    {
        public int Income { get; set; }
        public DateTime DeadlineTime { get; set; }
        public DateTime RemainingTime { get; set; }
        public int PlannedDistanceKm { get; set; }
        public string SourceCityId { get; set; }
        public string SourceCity { get; set; }
        public string SourceCompanyId { get; set; }
        public string SourceCompany { get; set; }
        public string DestinationCityId { get; set; }
        public string DestinationCity { get; set; }
        public string DestinationCompanyId { get; set; }
        public string DestinationCompany { get; set; }
        public string CargoId { get; set; }
        public string Cargo { get; set; }
        public float CargoMass { get; set; }
        public int UnitCount { get; set; }
        public string JobMarket { get; set; }
        public bool? CargoLoaded { get; set; }
    }

    public class CarJobV1
    {
        public bool OnJob { get; set; }
        public bool Finished { get; set; }
        public bool Cancelled { get; set; }
        public bool Delivered { get; set; }
        public string CargoId { get; set; }
        public string Cargo { get; set; }
        public uint UnitCount { get; set; }
        public string CityDestinationId { get; set; }
        public string CityDestination { get; set; }
        public string CompanyDestinationId { get; set; }
        public string CompanyDestination { get; set; }
        public string CitySourceId { get; set; }
        public string CitySource { get; set; }
        public string CompanySourceId { get; set; }
        public string CompanySource { get; set; }
        public ulong Income { get; set; }
        public DateTime DeliveryTime { get; set; }
        public DateTime RemainingDeliveryTime { get; set; }
        public uint PlannedDistanceKm { get; set; }
        public string Market { get; set; }
        public bool CustomerPrioTime { get; set; }
        public bool CustomerPrioCargoHandling { get; set; }
        public bool CustomerPrioVehicleAppearance { get; set; }
        public DateTime? StartingTime { get; set; }
        public DateTime? FinishedTime { get; set; }
        public long DeliveredRevenue { get; set; }
        public int DeliveredEarnedXp { get; set; }
        public float DeliveredCargoDamage { get; set; }
        public float DeliveredVehicleDamage { get; set; }
        public float DeliveredDistanceKm { get; set; }
        public DateTime? DeliveredArrivalTime { get; set; }
        public long CancelledPenalty { get; set; }
    }

    public class BusJobV1
    {
        public string Id { get; set; }
        public uint Count { get; set; }
        public float? AverageSatisfaction { get; set; }
        public List<BusJobAttributeV1> Attributes { get; set; }
    }

    public class BusJobAttributeV1
    {
        public uint Index { get; set; }
        public string Name { get; set; }
        public string Value { get; set; }
    }

    public class NavigationV1
    {
        public DateTime EstimatedTime { get; set; }
        public int EstimatedDistance { get; set; } // meters
        public int SpeedLimit { get; set; } // km/h
    }

    public class GameplayV1
    {
        public bool OnJob { get; set; }
        public bool JobFinished { get; set; }
        public bool JobCancelled { get; set; }
        public bool JobDelivered { get; set; }
        public bool Fined { get; set; }
        public bool Tollgate { get; set; }
        public bool Ferry { get; set; }
        public bool Train { get; set; }
        public bool Refuel { get; set; }
        public bool RefuelPayed { get; set; }

        public JobDeliveredV1 JobDeliveredDetails { get; set; }
        public JobCancelledV1 JobCancelledDetails { get; set; }
        public FinedV1 FinedDetails { get; set; }
        public TollgateV1 TollgateDetails { get; set; }
        public TransportV1 FerryDetails { get; set; }
        public TransportV1 TrainDetails { get; set; }
        public RefuelV1 RefuelDetails { get; set; }
        public bool BusJobCompleted { get; set; }
        public BusJobCompletedV1 BusJobCompletedDetails { get; set; }
        public bool BusJobCancelled { get; set; }
        public JobCancelledV1 BusJobCancelledDetails { get; set; }
    }

    public class JobDeliveredV1
    {
        public long Revenue { get; set; }
        public int EarnedXp { get; set; }
        public float CargoDamage { get; set; }
        public float DistanceKm { get; set; }
        public uint DeliveryTime { get; set; }
        public bool AutoParked { get; set; }
        public bool AutoLoaded { get; set; }
        public DateTime? StartedTime { get; set; }
        public DateTime? FinishedTime { get; set; }
    }

    public class BusJobCompletedV1
    {
        public long Revenue { get; set; }
        public int EarnedXp { get; set; }
        public float Satisfaction { get; set; }
        public float DistanceKm { get; set; }
        public uint DeliveryTime { get; set; }
    }

    public class JobCancelledV1
    {
        public long Penalty { get; set; }
        public DateTime? StartedTime { get; set; }
        public DateTime? FinishedTime { get; set; }
    }

    public class FinedV1
    {
        public long Amount { get; set; }
        public string Offence { get; set; }
    }

    public class TollgateV1
    {
        public long PayAmount { get; set; }
    }

    public class TransportV1
    {
        public long PayAmount { get; set; }
        public string SourceName { get; set; }
        public string TargetName { get; set; }
    }

    public class RefuelV1
    {
        public float Amount { get; set; }
    }

    public class PlacementV1
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float Heading { get; set; }
        public float Pitch { get; set; }
        public float Roll { get; set; }
    }

    public class Vector3V1
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
    }
}
