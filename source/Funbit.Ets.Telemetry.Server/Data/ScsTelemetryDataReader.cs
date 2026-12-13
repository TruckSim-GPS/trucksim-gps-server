using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json.Linq;
using SCSSdkClient;
using SCSSdkClient.Object;

namespace Funbit.Ets.Telemetry.Server.Data
{
    [StructLayout(LayoutKind.Sequential)]
    public struct QuickSaveZone
    {
        public uint PressRequest;
        public uint PressAck;
        public uint PressCount;
        public uint InputActive;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct InfotainmentZone
    {
        public uint RecipeSerial;
        public uint RecipeLength;
        public uint Request;
        public uint Target;
        public uint Status;
        public uint StatusSerial;
        public uint Page;
        public uint Pages;
        public uint TruckConfigCount;
        public uint PressCount;
        public uint RequestAck;
        public uint RequestResult;
    }

    public class ScsTelemetryDataReader : IDisposable
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const string ScsTelemetryMapName = "Local\\TSGPSTelemetry";
        public const long QuickSaveOffset = 30720;
        public const int QuickSavePluginRevision = 14;
        public const long InfotainmentOffset = 30736;
        public const long InfotainmentRecipeOffset = InfotainmentOffset + 64;
        public const int InfotainmentRecipeSize = 1024;
        public const int InfotainmentPluginRevision = 17;

        readonly SharedMemory _sharedMemory = new SharedMemory();
        readonly object _lock = new object();
        SCSTelemetry _sample;
        DateTime _sampledAt = DateTime.MinValue;
        readonly Dictionary<string, (uint Counter, DateTime At)> _quickSaveCounters = new Dictionary<string, (uint, DateTime)>();
        uint _awaitedAck;
        uint _countAtRequest;

        static readonly Lazy<ScsTelemetryDataReader> _instance = new Lazy<ScsTelemetryDataReader>(() => new ScsTelemetryDataReader());
        public static ScsTelemetryDataReader Instance => _instance.Value;

        ScsTelemetryDataReader()
        {
            // Create or open the shared memory mapping
            _sharedMemory.Connect(ScsTelemetryMapName);
        }

        public bool IsConnected => _sharedMemory.Hooked;

        public SCSTelemetry Sample(TimeSpan maxAge)
        {
            lock (_lock)
            {
                var now = DateTime.UtcNow;
                var age = now - _sampledAt;
                if (age >= maxAge || age < TimeSpan.Zero)
                {
                    // Plugin can leave SdkActive=true after a hard crash; trust the process scan.
                    _sample = Ets2ProcessHelper.IsEts2Running ? _sharedMemory.Update<SCSTelemetry>() : null;
                    _sampledAt = now;
                }
                return _sample;
            }
        }

        QuickSaveV1 QuickSaveFor(AppRequest request, SCSTelemetry scs, string game)
        {
            string device = request.DeviceId ?? "";
            uint counter = request.QuickSave.Value;
            var now = DateTime.UtcNow;
            bool known = _quickSaveCounters.TryGetValue(device, out var last);
            if (!known && _quickSaveCounters.Count >= 256)
            {
                foreach (var stale in _quickSaveCounters.Where(c => now - c.Value.At > TimeSpan.FromMinutes(1)).Select(c => c.Key).ToList())
                    _quickSaveCounters.Remove(stale);
                if (_quickSaveCounters.Count >= 256)
                    _quickSaveCounters.Clear();
            }
            _quickSaveCounters[device] = (counter, now);
            if (scs?.SdkActive != true || scs.DllVersion < QuickSavePluginRevision)
                return null;
            var zone = _sharedMemory.Read<QuickSaveZone>(QuickSaveOffset);
            if (known && counter != last.Counter && counter != 0)
            {
                zone.PressRequest++;
                _sharedMemory.Write(QuickSaveOffset, zone.PressRequest);
                _awaitedAck = zone.PressRequest;
                _countAtRequest = zone.PressCount;
                Log.InfoFormat("[{0}] Quick save {1} requested{2}", game, zone.PressRequest,
                    zone.InputActive == 0 ? " (the game is not taking input from TruckSim GPS right now)" : "");
            }
            if (_awaitedAck != 0 && zone.PressAck == _awaitedAck)
            {
                Log.InfoFormat("[{0}] Quick save {1} {2}", game, _awaitedAck,
                    zone.PressCount != _countAtRequest ? "pressed" : "not taken by the game");
                _awaitedAck = 0;
            }
            return new QuickSaveV1
            {
                Counter = counter,
                PressRequest = zone.PressRequest,
                PressAck = zone.PressAck,
                PressCount = zone.PressCount,
                InputActive = zone.InputActive != 0
            };
        }

        static long ZoneField(string field) => InfotainmentOffset + (long)Marshal.OffsetOf<InfotainmentZone>(field);

        public static InfotainmentV1 InfotainmentFor(SharedMemory memory, AppRequest request, uint pluginRevision)
        {
            if (pluginRevision < InfotainmentPluginRevision)
                return null;
            var zone = memory.Read<InfotainmentZone>(InfotainmentOffset);
            if (request?.InfotainmentRecipe != null && (zone.RecipeSerial != request.InfotainmentRecipeSerial || zone.Status == 0))
            {
                memory.Write(InfotainmentRecipeOffset, request.InfotainmentRecipe);
                memory.Write(ZoneField(nameof(InfotainmentZone.RecipeLength)), (uint)request.InfotainmentRecipe.Length);
                memory.Write(ZoneField(nameof(InfotainmentZone.RecipeSerial)), request.InfotainmentRecipeSerial);
            }
            if (request != null && request.InfotainmentRequest != 0 && zone.Request != request.InfotainmentRequest)
            {
                memory.Write(ZoneField(nameof(InfotainmentZone.Target)), request.InfotainmentTarget);
                memory.Write(ZoneField(nameof(InfotainmentZone.Request)), request.InfotainmentRequest);
            }
            uint ack = memory.Read<uint>(ZoneField(nameof(InfotainmentZone.RequestAck)));
            return new InfotainmentV1
            {
                Status = zone.Status,
                StatusSerial = zone.StatusSerial,
                Page = zone.Page,
                Pages = zone.Pages,
                TruckConfigCount = zone.TruckConfigCount,
                PressCount = zone.PressCount,
                RequestAck = ack,
                RequestResult = memory.Read<uint>(ZoneField(nameof(InfotainmentZone.RequestResult)))
            };
        }

        SaveV1 SaveFor(AppRequest request, SCSTelemetry scs, string profileDir, string game)
        {
            SaveWatcher.Asked(request, profileDir == null ? null : Path.Combine(profileDir, "save"));
            return new SaveV1
            {
                Now = SaveWatcher.ToUnixMs(DateTime.UtcNow),
                Profile = profileDir != null ? request.ProfileType + "/" + request.ProfileId : null,
                QuickSave = QuickSaveFor(request, scs, game),
                Read = SaveWatcher.ReadFor(request),
                FailedRead = SaveWatcher.FailedReadFor(request)
            };
        }

        static JObject ConfigFor(AppRequest request, string profileDir)
        {
            var values = profileDir != null ? ProfileWatcher.ReadConfig(Path.Combine(profileDir, "config.cfg")) : null;
            var config = new JObject();
            foreach (var key in request.Config)
                config[key] = values != null && values.TryGetValue(key, out var value) ? new JValue(value) : JValue.CreateNull();
            return config;
        }

        public TelemetryV1 Read(AppRequest request = null)
        {
            lock (_lock)
            {
                var scs = Sample(TimeSpan.Zero);
                bool live = scs?.SdkActive == true;
                string gameKey = scs?.Game == SCSGame.Ats ? "ats" : "ets2";
                var profileDir = live && request?.ProfileId != null ? ProfileWatcher.ProfileDir(gameKey, request.ProfileType, request.ProfileId) : null;
                var busJob = live ? MapBusJob(scs) : null;
                if (request?.Log != null)
                    GameLogFilter.Asked(request);
                if (request?.Modules != null)
                    GameModules.Asked(request);
                if (request?.Files != null)
                    FileLines.Asked(request);
                if (request?.Log != null || request?.Modules != null || request?.Files != null)
                    ProfileWatcher.Start();

                var game = new GameV1
                {
                    Connected = scs?.SdkActive == true,
                    GameName = scs?.Game == SCSGame.Ets2 ? "ETS2" : scs?.Game == SCSGame.Ats ? "ATS" : null,
                    Time = scs?.CommonValues?.GameTime?.Date ?? DateTime.MinValue,
                    Paused = scs?.Paused ?? false,
                    Version = scs != null ? $"{scs.GameVersion.Major}.{scs.GameVersion.Minor}" : null,
                    GameProductVersion = Ets2ProcessHelper.LastRunningGameProductVersion,
                    TelemetryPluginVersion = scs?.DllVersion.ToString(),
                    TimeScale = scs?.CommonValues?.Scale ?? 0f,
                    NextRestStopTime = scs?.CommonValues?.NextRestStopTime?.Date ?? DateTime.MinValue,
                    MandatoryBreakTime = live ? scs.MandatoryBreakTime?.Date : null,
                    MultiplayerTimeOffset = scs?.MultiplayerTimeOffset ?? 0
                };

                var truck = MapTruck(scs);
                var trailers = MapTrailers(scs);
                var job = MapJob(scs);
                var nav = MapNavigation(scs);
                // Event flags are toggles that stay in shared memory from the last game session until the SDK is live.
                var gameplay = MapGameplay(scs?.SdkActive == true ? scs : null);

                return new TelemetryV1
                {
                    ServerVersion = CloudConfig.ProtocolVersion,
                    Game = game,
                    Truck = truck,
                    Trailers = trailers,
                    Job = job,
                    CarJob = live ? MapCarJob(scs.CarJobValues) : null,
                    BusJob = busJob,
                    Navigation = nav,
                    Gameplay = gameplay,
                    TruckersMp = TruckersMpBlockReader.Instance.ReadHeader(),
                    Save = request?.QuickSave != null ? SaveFor(request, scs, profileDir, gameKey) : null,
                    Config = request?.Config != null ? ConfigFor(request, profileDir) : null,
                    Log = request?.Log != null ? GameLogFilter.LinesFor(request) : null,
                    Modules = request?.Modules != null ? GameModules.For(request) : null,
                    Files = request?.Files != null ? FileLines.LinesFor(request) : null,
                    Events = live && request?.EventsSession != null ? EventLogReader.Instance.Read(request.EventsSession.Value, request.EventsSeq) : null,
                    Infotainment = live ? InfotainmentFor(_sharedMemory, request, scs.DllVersion) : null
                };
            }
        }

        static TruckV1 MapTruck(SCSTelemetry scs)
        {
            var t = scs?.TruckValues;
            var curr = t?.CurrentValues;
            var dash = curr?.DashboardValues;
            var motor = curr?.MotorValues;
            var lights = curr?.LightsValues;
            var caps = t?.ConstantsValues?.CapacityValues;
            var warn = t?.ConstantsValues?.WarningFactorValues;
            var ctrl = scs?.ControlValues;

            return new TruckV1
            {
                Id = t?.ConstantsValues?.BrandId,
                Make = t?.ConstantsValues?.Brand,
                Model = t?.ConstantsValues?.Name ?? t?.ConstantsValues?.Id,
                LicensePlate = t?.ConstantsValues?.LicensePlate,
                LicensePlateCountry = t?.ConstantsValues?.LicensePlateCountry,
                LicensePlateCountryId = t?.ConstantsValues?.LicensePlateCountryId,

                Speed = dash?.Speed?.Kph ?? 0f,
                CruiseControlOn = dash?.CruiseControl ?? false,
                CruiseControlSpeed = dash?.CruiseControlSpeed?.Kph ?? 0f,
                Odometer = dash?.Odometer ?? 0f,

                Gear = motor?.GearValues?.Selected ?? 0,
                DisplayedGear = dash?.GearDashboards ?? 0,
                ForwardGears = (int)(t?.ConstantsValues?.MotorValues?.ForwardGearCount ?? 0u),
                ReverseGears = (int)(t?.ConstantsValues?.MotorValues?.ReverseGearCount ?? 0u),
                EngineRpm = dash?.RPM ?? 0f,
                EngineRpmMax = t?.ConstantsValues?.MotorValues?.EngineRpmMax ?? 0f,

                Fuel = dash?.FuelValue?.Amount ?? 0f,
                FuelCapacity = caps?.Fuel ?? 0f,
                FuelAverageConsumption = dash?.FuelValue?.AverageConsumption ?? 0f,
                FuelRange = dash?.FuelValue?.Range ?? 0f,

                WearEngine = curr?.DamageValues?.Engine ?? 0f,
                WearTransmission = curr?.DamageValues?.Transmission ?? 0f,
                WearCabin = curr?.DamageValues?.Cabin ?? 0f,
                WearChassis = curr?.DamageValues?.Chassis ?? 0f,
                WearWheels = curr?.DamageValues?.WheelsAvg ?? 0f,

                // input values
                UserSteer = ctrl?.InputValues?.Steering ?? 0f,
                UserThrottle = ctrl?.InputValues?.Throttle ?? 0f,
                UserBrake = ctrl?.InputValues?.Brake ?? 0f,
                UserClutch = ctrl?.InputValues?.Clutch ?? 0f,
                GameSteer = ctrl?.GameValues?.Steering ?? 0f,
                GameThrottle = ctrl?.GameValues?.Throttle ?? 0f,
                GameBrake = ctrl?.GameValues?.Brake ?? 0f,
                GameClutch = ctrl?.GameValues?.Clutch ?? 0f,

                RetarderBrake = (int)(motor?.BrakeValues?.RetarderLevel ?? 0u),
                RetarderStepCount = (int)(t?.ConstantsValues?.MotorValues?.RetarderStepCount ?? 0u),
                ShifterSlot = (int)(motor?.GearValues?.HShifterSlot ?? 0u),
                ShifterType = t?.ConstantsValues?.MotorValues?.ShifterTypeValue.ToString().ToLowerInvariant(),

                EngineOn = curr?.EngineEnabled ?? false,
                ElectricOn = curr?.ElectricEnabled ?? false,
                WipersOn = dash?.Wipers ?? false,
                ParkBrakeOn = motor?.BrakeValues?.ParkingBrake ?? false,
                MotorBrakeOn = motor?.BrakeValues?.MotorBrake ?? false,

                AirPressure = motor?.BrakeValues?.AirPressure ?? 0f,
                AirPressureWarningOn = dash?.WarningValues?.AirPressure ?? false,
                AirPressureWarningValue = warn?.AirPressure ?? 0f,
                AirPressureEmergencyOn = dash?.WarningValues?.AirPressureEmergency ?? false,
                AirPressureEmergencyValue = warn?.AirPressureEmergency ?? 0f,
                BrakeTemperature = motor?.BrakeValues?.Temperature ?? 0f,
                Adblue = dash?.AdBlue ?? 0f,
                AdblueCapacity = caps?.AdBlue ?? 0f,
                OilTemperature = dash?.OilTemperature ?? 0f,
                OilPressure = dash?.OilPressure ?? 0f,
                OilPressureWarningOn = dash?.WarningValues?.OilPressure ?? false,
                OilPressureWarningValue = warn?.OilPressure ?? 0f,
                WaterTemperature = dash?.WaterTemperature ?? 0f,
                WaterTemperatureWarningOn = dash?.WarningValues?.WaterTemperature ?? false,
                WaterTemperatureWarningValue = warn?.WaterTemperature ?? 0f,
                BatteryVoltage = dash?.BatteryVoltage ?? 0f,
                BatteryVoltageWarningOn = dash?.WarningValues?.BatteryVoltage ?? false,
                BatteryVoltageWarningValue = warn?.BatteryVoltage ?? 0f,

                LightsDashboardValue = lights?.DashboardBacklight ?? 0f,
                LightsDashboardOn = (lights?.DashboardBacklight ?? 0f) > 0f,
                BlinkerLeftActive = lights?.BlinkerLeftActive ?? false,
                BlinkerRightActive = lights?.BlinkerRightActive ?? false,
                BlinkerLeftOn = lights?.BlinkerLeftOn ?? false,
                BlinkerRightOn = lights?.BlinkerRightOn ?? false,
                LightsParkingOn = lights?.Parking ?? false,
                LightsBeamLowOn = lights?.BeamLow ?? false,
                LightsBeamHighOn = lights?.BeamHigh ?? false,
                LightsAuxFrontOn = (lights?.AuxFront ?? AuxLevel.Off) != AuxLevel.Off,
                LightsAuxRoofOn = (lights?.AuxRoof ?? AuxLevel.Off) != AuxLevel.Off,
                LightsBeaconOn = lights?.Beacon ?? false,
                LightsBrakeOn = lights?.Brake ?? false,
                LightsReverseOn = lights?.Reverse ?? false,

                Placement = new PlacementV1
                {
                    X = (float)(curr?.PositionValue?.Position?.X ?? 0),
                    Y = (float)(curr?.PositionValue?.Position?.Y ?? 0),
                    Z = (float)(curr?.PositionValue?.Position?.Z ?? 0),
                    Heading = curr?.PositionValue?.Orientation?.Heading ?? 0f,
                    Pitch = curr?.PositionValue?.Orientation?.Pitch ?? 0f,
                    Roll = curr?.PositionValue?.Orientation?.Roll ?? 0f
                },
                Acceleration = new Vector3V1
                {
                    X = curr?.AccelerationValues?.LinearVelocity?.X ?? 0f,
                    Y = curr?.AccelerationValues?.LinearVelocity?.Y ?? 0f,
                    Z = curr?.AccelerationValues?.LinearVelocity?.Z ?? 0f
                },
                Head = new Vector3V1
                {
                    X = t?.Positioning?.Head?.X ?? 0f,
                    Y = t?.Positioning?.Head?.Y ?? 0f,
                    Z = t?.Positioning?.Head?.Z ?? 0f
                },
                Cabin = new Vector3V1
                {
                    X = t?.Positioning?.Cabin?.X ?? 0f,
                    Y = t?.Positioning?.Cabin?.Y ?? 0f,
                    Z = t?.Positioning?.Cabin?.Z ?? 0f
                },
                Hook = new Vector3V1
                {
                    X = t?.Positioning?.Hook?.X ?? 0f,
                    Y = t?.Positioning?.Hook?.Y ?? 0f,
                    Z = t?.Positioning?.Hook?.Z ?? 0f
                }
            };
        }

        static List<TrailerV1> MapTrailers(SCSTelemetry scs)
        {
            var list = new List<TrailerV1>();
            var arr = scs?.TrailerValues;
            if (arr == null) return list;

            foreach (var tr in arr)
            {
                if (tr == null) continue;
                list.Add(new TrailerV1
                {
                    Attached = tr.Attached,
                    Id = tr.Id,
                    Name = tr.Name,
                    BrandId = tr.BrandId,
                    Brand = tr.Brand,
                    LicensePlate = tr.LicensePlate,
                    LicensePlateCountryId = tr.LicensePlateCountryId,
                    LicensePlateCountry = tr.LicensePlateCountry,
                    WearChassis = tr.DamageValues?.Chassis ?? 0f,
                    WearWheels = tr.DamageValues?.Wheels ?? 0f,
                    WearBody = tr.DamageValues?.Body ?? 0f,
                    CargoDamage = tr.DamageValues?.Cargo ?? 0f,
                    Placement = new PlacementV1
                    {
                        X = (float)(tr.Position?.Position?.X ?? 0),
                        Y = (float)(tr.Position?.Position?.Y ?? 0),
                        Z = (float)(tr.Position?.Position?.Z ?? 0),
                        Heading = tr.Position?.Orientation?.Heading ?? 0f,
                        Pitch = tr.Position?.Orientation?.Pitch ?? 0f,
                        Roll = tr.Position?.Orientation?.Roll ?? 0f
                    }
                });
            }

            return list;
        }

        static JobV1 MapJob(SCSTelemetry scs)
        {
            var j = scs?.JobValues;
            if (j == null) return new JobV1();
            return new JobV1
            {
                Income = (int)j.Income,
                DeadlineTime = j.DeliveryTime?.Date ?? DateTime.MinValue,
                RemainingTime = j.RemainingDeliveryTime?.Date ?? DateTime.MinValue,
                PlannedDistanceKm = (int)j.PlannedDistanceKm,
                SourceCityId = j.CitySourceId,
                SourceCity = j.CitySource,
                SourceCompanyId = j.CompanySourceId,
                SourceCompany = j.CompanySource,
                DestinationCityId = j.CityDestinationId,
                DestinationCity = j.CityDestination,
                DestinationCompanyId = j.CompanyDestinationId,
                DestinationCompany = j.CompanyDestination,
                CargoId = j.CargoValues?.Id,
                Cargo = j.CargoValues?.Name,
                CargoMass = j.CargoValues?.Mass ?? 0f,
                UnitCount = (int)(j.CargoValues?.UnitCount ?? 0u),
                JobMarket = j.Market.ToString(),
                CargoLoaded = j.CargoLoaded
            };
        }

        static DateTime? GameDate(SCSTelemetry.Time time) => time?.Value > 0 ? time.Date : (DateTime?)null;

        static BusJobV1 MapBusJob(SCSTelemetry scs)
        {
            var channels = scs.Sdk115ChannelValues;
            float? satisfaction = channels.BusJobAverageSatisfactionRegistered && channels.BusJobAverageSatisfactionHasValue
                ? channels.BusJobAverageSatisfaction
                : (float?)null;
            return BusJobBlockReader.ToBusJob(BusJobBlockReader.Instance.Read() ?? scs.BusJobConfig, satisfaction);
        }

        static CarJobV1 MapCarJob(SCSTelemetry.CarJob c)
        {
            return new CarJobV1
            {
                OnJob = c.OnJob,
                Finished = c.Finished,
                Cancelled = c.Cancelled,
                Delivered = c.Delivered,
                CargoId = c.CargoId,
                Cargo = c.Cargo,
                UnitCount = c.UnitCount,
                CityDestinationId = c.CityDestinationId,
                CityDestination = c.CityDestination,
                CompanyDestinationId = c.CompanyDestinationId,
                CompanyDestination = c.CompanyDestination,
                CitySourceId = c.CitySourceId,
                CitySource = c.CitySource,
                CompanySourceId = c.CompanySourceId,
                CompanySource = c.CompanySource,
                Income = c.Income,
                DeliveryTime = c.DeliveryTime.Date,
                RemainingDeliveryTime = c.RemainingDeliveryTime.Date,
                PlannedDistanceKm = c.PlannedDistanceKm,
                Market = c.Market,
                CustomerPrioTime = c.CustomerPrioTime,
                CustomerPrioCargoHandling = c.CustomerPrioCargoHandling,
                CustomerPrioVehicleAppearance = c.CustomerPrioVehicleAppearance,
                StartingTime = GameDate(c.StartingTime),
                FinishedTime = GameDate(c.FinishedTime),
                DeliveredRevenue = c.DeliveredRevenue,
                DeliveredEarnedXp = c.DeliveredEarnedXp,
                DeliveredCargoDamage = c.DeliveredCargoDamage,
                DeliveredVehicleDamage = c.DeliveredVehicleDamage,
                DeliveredDistanceKm = c.DeliveredDistanceKm,
                DeliveredArrivalTime = GameDate(c.DeliveredArrivalTime),
                CancelledPenalty = c.CancelledPenalty
            };
        }

        static NavigationV1 MapNavigation(SCSTelemetry scs)
        {
            var n = scs?.NavigationValues;
            if (n == null) return new NavigationV1();
            // EstimatedTime: represent relative seconds as ISO-like baseline from DateTime.MinValue
            var eta = DateTime.MinValue.AddSeconds(n.NavigationTime >= 0 && n.NavigationTime < 3e11 ? n.NavigationTime : 0);
            return new NavigationV1
            {
                EstimatedTime = eta,
                EstimatedDistance = (int)n.NavigationDistance,
                SpeedLimit = (int)(n.SpeedLimit?.Kph ?? 0f)
            };
        }

        static GameplayV1 MapGameplay(SCSTelemetry scs)
        {
            var se = scs?.SpecialEventsValues;
            var gp = scs?.GamePlay;
            var bus = scs?.BusJobEventValues;

            return new GameplayV1
            {
                OnJob = se?.OnJob ?? false,
                JobFinished = se?.JobFinished ?? false,
                JobCancelled = se?.JobCancelled ?? false,
                JobDelivered = se?.JobDelivered ?? false,
                Fined = se?.Fined ?? false,
                Tollgate = se?.Tollgate ?? false,
                Ferry = se?.Ferry ?? false,
                Train = se?.Train ?? false,
                Refuel = se?.Refuel ?? false,
                RefuelPayed = se?.RefuelPayed ?? false,

                JobDeliveredDetails = new JobDeliveredV1
                {
                    Revenue = gp?.JobDelivered?.Revenue ?? 0,
                    EarnedXp = gp?.JobDelivered?.EarnedXp ?? 0,
                    CargoDamage = gp?.JobDelivered?.CargoDamage ?? 0f,
                    DistanceKm = gp?.JobDelivered?.DistanceKm ?? 0f,
                    DeliveryTime = gp?.JobDelivered?.DeliveryTime?.Value ?? 0,
                    AutoParked = gp?.JobDelivered?.AutoParked ?? false,
                    AutoLoaded = gp?.JobDelivered?.AutoLoaded ?? false,
                    StartedTime = GameDate(gp?.JobDelivered?.Started),
                    FinishedTime = GameDate(gp?.JobDelivered?.Finished),
                },
                JobCancelledDetails = new JobCancelledV1
                {
                    Penalty = gp?.JobCancelled?.Penalty ?? 0,
                    StartedTime = GameDate(gp?.JobCancelled?.Started),
                    FinishedTime = GameDate(gp?.JobCancelled?.Finished),
                },
                FinedDetails = new FinedV1
                {
                    Amount = gp?.FinedEvent?.Amount ?? 0,
                    Offence = (gp?.FinedEvent?.Offence ?? SCSSdkClient.Offence.NoValue).ToString(),
                },
                TollgateDetails = new TollgateV1
                {
                    PayAmount = gp?.TollgateEvent?.PayAmount ?? 0,
                },
                FerryDetails = new TransportV1
                {
                    PayAmount = gp?.FerryEvent?.PayAmount ?? 0,
                    SourceName = gp?.FerryEvent?.SourceName,
                    TargetName = gp?.FerryEvent?.TargetName,
                },
                TrainDetails = new TransportV1
                {
                    PayAmount = gp?.TrainEvent?.PayAmount ?? 0,
                    SourceName = gp?.TrainEvent?.SourceName,
                    TargetName = gp?.TrainEvent?.TargetName,
                },
                RefuelDetails = new RefuelV1
                {
                    Amount = gp?.RefuelEvent?.Amount ?? 0f,
                },
                BusJobCompleted = bus?.Completed ?? false,
                BusJobCompletedDetails = new BusJobCompletedV1
                {
                    Revenue = bus?.CompletedRevenue ?? 0,
                    EarnedXp = bus?.CompletedEarnedXp ?? 0,
                    Satisfaction = bus?.CompletedPassengerSatisfaction ?? 0f,
                    DistanceKm = bus?.CompletedDistanceKm ?? 0f,
                    DeliveryTime = bus?.CompletedDeliveryTime ?? 0,
                },
                BusJobCancelled = bus?.Cancelled ?? false,
                BusJobCancelledDetails = new JobCancelledV1
                {
                    Penalty = bus?.CancelledPenalty ?? 0,
                }
            };
        }

        public void Dispose()
        {
            _sharedMemory?.Disconnect();
        }
    }
}
