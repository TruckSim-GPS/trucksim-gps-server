using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Funbit.Ets.Telemetry.Server.Data;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SCSSdkClient;
using SCSSdkClient.Object;

namespace PairingTests
{
    static partial class Program
    {
        static readonly string[] BusJobLegStops = { "osnabruck|Osnabrück", "bremen|Bremen", "hamburg|Hamburg", "kiel|Kiel" };

        static void WriteBusAttribute(MemoryMappedViewAccessor view, int slot, uint index, string name, string value)
        {
            int at = BusJobBlockReader.AttributesOffset + slot * BusJobBlockReader.AttributeSize;
            view.Write(at, index);
            view.Write(at + 4, 0u);
            WriteText(view, at + 8, name);
            WriteText(view, at + 72, value);
        }

        static void WriteText(MemoryMappedViewAccessor view, int at, string text)
        {
            var bytes = new byte[64];
            Encoding.UTF8.GetBytes(text).CopyTo(bytes, 0);
            view.WriteArray(at, bytes, 0, bytes.Length);
        }

        static int WriteBusJob(MemoryMappedViewAccessor view, int sequence, uint count, bool withActualDeparture)
        {
            var attributes = new System.Collections.Generic.List<(uint, string, string)>
            {
                (uint.MaxValue, "bus.stages.count", "3"),
                (uint.MaxValue, "bus.stages.current", "0"),
                (uint.MaxValue, "income", "4365"),
                (uint.MaxValue, "planned_distance.km", "252"),
                (uint.MaxValue, "bus_job.market", "quick_job"),
            };
            for (uint leg = 0; leg < 3; leg++)
            {
                var from = BusJobLegStops[leg].Split('|');
                var to = BusJobLegStops[leg + 1].Split('|');
                attributes.Add((leg, "source_stop.type", "city"));
                attributes.Add((leg, "source_stop.id", from[0]));
                attributes.Add((leg, "source_stop.name", from[1]));
                attributes.Add((leg, "destination_stop.type", "city"));
                attributes.Add((leg, "destination_stop.id", to[0]));
                attributes.Add((leg, "destination_stop.name", to[1]));
                attributes.Add((leg, "source_stop.departure_time.planned", (600 + leg * 90).ToString()));
                attributes.Add((leg, "destination_stop.arrival_time.planned", (680 + leg * 90).ToString()));
                attributes.Add((leg, "source_stop.entering_passengers.planned", (25 + leg).ToString()));
                attributes.Add((leg, "destination_stop.leaving_passengers.planned", (17 + leg).ToString()));
            }
            if (withActualDeparture)
                attributes.Insert(15, (0u, "source_stop.departure_time.actual", "600"));
            view.Write(0, sequence + 1);
            uint stored = Math.Min(count, (uint)attributes.Count);
            for (int i = 0; i < stored; i++)
                WriteBusAttribute(view, i, attributes[i].Item1, attributes[i].Item2, attributes[i].Item3);
            view.Write(BusJobBlockReader.ConfigOffset + 4, count);
            view.Write(BusJobBlockReader.ConfigOffset + 8, stored);
            WriteText(view, BusJobBlockReader.ConfigOffset + 12, "bus_job");
            view.Write(0, sequence + 2);
            return sequence + 2;
        }

        static void BusJobBlock()
        {
            string name = "Local\\TSGPSBusJobTest" + Guid.NewGuid().ToString("N");
            using (var reader = new BusJobBlockReader(name))
            using (var map = MemoryMappedFile.OpenExisting(name))
            using (var view = map.CreateViewAccessor(0, BusJobBlockReader.MapSize))
            {
                Check(reader.Read() == null, "a block no plugin wrote reads as null");
                Check(BusJobBlockReader.ToBusJob(null, null) == null, "no block, no bus job");

                view.Write(4, 1u);
                int sequence = WriteBusJob(view, 0, 35, false);
                var job = BusJobBlockReader.ToBusJob(reader.Read(), 0.65f);
                Check(job.Id == "bus_job" && job.Count == 35 && job.Attributes.Count == 35 && job.AverageSatisfaction == 0.65f,
                      "the configuration id, the attribute count the game sent and the satisfaction channel");
                Check(job.Attributes[0].Index == uint.MaxValue && job.Attributes[0].Name == "bus.stages.count" && job.Attributes[0].Value == "3"
                      && job.Attributes[5].Index == 0 && job.Attributes[7].Value == "Osnabrück"
                      && job.Attributes[34].Index == 2 && job.Attributes[34].Name == "destination_stop.leaving_passengers.planned" && job.Attributes[34].Value == "19",
                      "every attribute in the game's order with its leg index, UTF-8 values");

                sequence = WriteBusJob(view, sequence, 36, true);
                job = BusJobBlockReader.ToBusJob(reader.Read(), null);
                Check(job.Attributes.Count == 36 && job.Attributes[15].Index == 0 && job.Attributes[15].Name == "source_stop.departure_time.actual"
                      && job.Attributes[15].Value == "600" && job.AverageSatisfaction == null,
                      "an attribute the game adds appears with the next update; no channel value is null");

                sequence = WriteBusJob(view, sequence, 36, true);
                view.Write(BusJobBlockReader.ConfigOffset + 4, 40u);
                view.Write(0, sequence + 1);
                Check(BusJobBlockReader.ToBusJob(reader.Read(), null).Count == 36, "a block being written: the last complete read");
                view.Write(0, sequence + 2);
                Check(BusJobBlockReader.ToBusJob(reader.Read(), null).Count == 40, "then the new one");

                sequence = WriteBusJob(view, sequence + 2, 36, true);
                view.Write(BusJobBlockReader.ConfigOffset + 8, 32u);
                view.Write(0, sequence + 2);
                job = BusJobBlockReader.ToBusJob(reader.Read(), null);
                Check(job.Count == 36 && job.Attributes.Count == 32 && job.Attributes[31].Name == "destination_stop.name",
                      "32 of 36 stored (the main map's block): the count the game sent, the attributes kept");

                view.Write(BusJobBlockReader.ConfigOffset + 4, 0u);
                view.Write(BusJobBlockReader.ConfigOffset + 8, 0u);
                view.Write(0, sequence + 4);
                job = BusJobBlockReader.ToBusJob(reader.Read(), 1f);
                Check(job.Count == 0 && job.Attributes.Count == 0, "an empty bus_job configuration reads as no attributes");

                WriteBusJob(view, sequence + 2, 35, false);
                Check(BusJobBlockReader.ToBusJob(reader.Read(), null).Attributes.Count == 35,
                    "the next game session restarts the sequence: a job that reaches the same number is still read");
            }
        }

        static void SdkChannelDecode()
        {
            var raw = new byte[32 * 1024];
            raw[0] = 1;
            BitConverter.GetBytes(1150u).CopyTo(raw, 64);
            BitConverter.GetBytes(600).CopyTo(raw, 22744);
            raw[22752] = 1;
            var scs = new SCSSdkConvert().Convert(raw);
            Check(scs.CommonValues.GameTime.Value == 1150 && scs.MandatoryBreakTime == null, "mandatory.break registered without a value: unknown");
            raw[22753] = 1;
            scs = new SCSSdkConvert().Convert(raw);
            Check(scs.MandatoryBreakTime?.Date == new DateTime(1, 1, 2, 5, 10, 0), "with a value: game time + minutes, NextRestStopTime's encoding");
            raw[22752] = 0;
            Check(new SCSSdkConvert().Convert(raw).MandatoryBreakTime == null, "not registered: unknown");

            BitConverter.GetBytes(4365L).CopyTo(raw, 30056);
            BitConverter.GetBytes(12000L).CopyTo(raw, 30064);
            BitConverter.GetBytes(233).CopyTo(raw, 30072);
            BitConverter.GetBytes(0.437f).CopyTo(raw, 30076);
            BitConverter.GetBytes(252f).CopyTo(raw, 30080);
            BitConverter.GetBytes(244u).CopyTo(raw, 30084);
            raw[30088] = 1;
            var bus = new SCSSdkConvert().Convert(raw).BusJobEventValues;
            Check(bus.Completed && !bus.Cancelled && bus.CompletedRevenue == 4365 && bus.CancelledPenalty == 12000 && bus.CompletedEarnedXp == 233
                  && bus.CompletedPassengerSatisfaction == 0.437f && bus.CompletedDistanceKm == 252f && bus.CompletedDeliveryTime == 244,
                "zone 16: the bus job event toggles and details");
        }

        static void SdkTimeRanges()
        {
            var raw = new byte[32 * 1024];
            raw[0] = 1;
            BitConverter.GetBytes(4294911947L).CopyTo(raw, 32);
            Check(new SCSSdkConvert().Convert(raw).MultiplayerTimeOffset == -55349, "multiplayer.time.offset: s32 in the low half");
            BitConverter.GetBytes(2880L).CopyTo(raw, 32);
            Check(new SCSSdkConvert().Convert(raw).MultiplayerTimeOffset == 2880, "multiplayer.time.offset: positive");

            BitConverter.GetBytes(100u).CopyTo(raw, 64);
            BitConverter.GetBytes(-300).CopyTo(raw, 500);
            Check(new SCSSdkConvert().Convert(raw).CommonValues.NextRestStopTime.Value == 0, "rest.stop below game time 0: minute 0");
            BitConverter.GetBytes(540).CopyTo(raw, 500);
            Check(new SCSSdkConvert().Convert(raw).CommonValues.NextRestStopTime.Value == 640, "game time + rest.stop");
            BitConverter.GetBytes(3000000000u).CopyTo(raw, 64);
            Check(new SCSSdkConvert().Convert(raw).CommonValues.NextRestStopTime.Value == 3000000540u, "game time above 2^31 + rest.stop");

            var minutesToDate = typeof(SCSTelemetry).GetMethod("MinutesToDate", BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(int) }, null);
            Check((DateTime)minutesToDate.Invoke(null, new object[] { int.MinValue }) == new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(2147483648d),
                "int.MinValue minutes");

            var mapNavigation = typeof(ScsTelemetryDataReader).GetMethod("MapNavigation", BindingFlags.NonPublic | BindingFlags.Static);
            var navigationTime = typeof(SCSTelemetry.Navigation).GetProperty("NavigationTime");
            foreach (var seconds in new[] { -1f, float.NaN, float.PositiveInfinity, 3.2e11f, 90f })
            {
                var scs = new SCSTelemetry();
                navigationTime.SetValue(scs.NavigationValues, seconds);
                var eta = ((NavigationV1)mapNavigation.Invoke(null, new object[] { scs })).EstimatedTime;
                Check(eta == DateTime.MinValue.AddSeconds(seconds == 90f ? 90 : 0), $"navigation.time {seconds}");
            }
        }

        static void SdkJobJson()
        {
            var empty = JObject.Parse(JsonConvert.SerializeObject(new TelemetryV1 { Game = new GameV1(), Gameplay = new GameplayV1 { JobDeliveredDetails = new JobDeliveredV1() } }, JsonHelper.RestSettings));
            Check(empty["game"]["mandatoryBreakTime"]?.Type == JTokenType.Null && (long)empty["game"]["multiplayerTimeOffset"] == 0,
                "game: mandatoryBreakTime null when unknown");
            Check(empty["carJob"]?.Type == JTokenType.Null && empty["busJob"]?.Type == JTokenType.Null, "carJob and busJob are null without the game");
            var job = JObject.Parse(JsonConvert.SerializeObject(new JobV1(), JsonHelper.RestSettings));
            Check(job["cargoLoaded"]?.Type == JTokenType.Null && (bool)JObject.Parse(JsonConvert.SerializeObject(new JobV1 { CargoLoaded = true }, JsonHelper.RestSettings))["cargoLoaded"],
                "job: cargoLoaded null when the SDK has no value"); 
            Check(empty["gameplay"]["jobDeliveredDetails"]["kind"] == null
                  && empty["gameplay"]["busJobCompleted"]?.Type == JTokenType.Boolean && empty["gameplay"]["busJobCancelled"]?.Type == JTokenType.Boolean,
                "gameplay: no job kind, the bus toggles are booleans");

            var telemetry = new TelemetryV1
            {
                Game = new GameV1 { MandatoryBreakTime = new DateTime(1, 1, 2, 5, 50, 0, DateTimeKind.Utc) },
                CarJob = new CarJobV1 { Market = "quick_job", CustomerPrioTime = true },
                BusJob = new BusJobV1
                {
                    Id = "bus_job", Count = 2, Attributes = new System.Collections.Generic.List<BusJobAttributeV1>
                    {
                        new BusJobAttributeV1 { Index = uint.MaxValue, Name = "bus_job.market", Value = "company_job" },
                        new BusJobAttributeV1 { Index = 0, Name = "source_stop.name", Value = "Bremen" }
                    }
                },
                Gameplay = new GameplayV1
                {
                    BusJobCompleted = true,
                    BusJobCompletedDetails = new BusJobCompletedV1 { Revenue = 4365, EarnedXp = 233, Satisfaction = 0.437f, DistanceKm = 252, DeliveryTime = 244 },
                    BusJobCancelledDetails = new JobCancelledV1 { Penalty = 12000 }
                }
            };
            var json = JObject.Parse(JsonConvert.SerializeObject(telemetry, JsonHelper.RestSettings));
            Check(json["game"]["mandatoryBreakTime"].ToString(Formatting.None) == "\"0001-01-02T05:50:00Z\"", "mandatoryBreakTime like nextRestStopTime");
            var car = json["carJob"];
            Check((string)car["market"] == "quick_job" && (bool)car["customerPrioTime"] && !(bool)car["customerPrioCargoHandling"] && !(bool)car["customerPrioVehicleAppearance"],
                "carJob: market and priorities");
            var bus = json["busJob"];
            var attribute = bus["attributes"][1];
            Check((string)bus["id"] == "bus_job" && (uint)bus["count"] == 2 && bus["averageSatisfaction"].Type == JTokenType.Null
                  && (uint)bus["attributes"][0]["index"] == uint.MaxValue && (int)attribute["index"] == 0 && (string)attribute["name"] == "source_stop.name"
                  && (string)attribute["value"] == "Bremen" && attribute.Count() == 3, "busJob: the configuration block, index, name and value per attribute");
            var gameplay = json["gameplay"];
            Check((bool)gameplay["busJobCompleted"] && (long)gameplay["busJobCompletedDetails"]["revenue"] == 4365 && (int)gameplay["busJobCompletedDetails"]["earnedXp"] == 233
                  && gameplay["busJobCompletedDetails"]["satisfaction"] != null && (uint)gameplay["busJobCompletedDetails"]["deliveryTime"] == 244
                  && (long)gameplay["busJobCancelledDetails"]["penalty"] == 12000, "bus job event details in camelCase");
            var truck = JObject.Parse(JsonConvert.SerializeObject(new TruckV1 { WearEngine = 0.1f, WearTransmission = 0.2f, WearCabin = 0.3f, WearChassis = 0.4f, WearWheels = 0.5f }, JsonHelper.RestSettings));
            Check((float)truck["wearEngine"] == 0.1f && (float)truck["wearTransmission"] == 0.2f && (float)truck["wearCabin"] == 0.3f
                  && (float)truck["wearChassis"] == 0.4f && (float)truck["wearWheels"] == 0.5f, "truck wear fields");
        }

        static void SetSdk(object target, string property, object value) => target.GetType().GetProperty(property).SetValue(target, value);

        static void JobEventTimes()
        {
            var scs = new SCSTelemetry();
            DateTime At(uint minutes) => new SCSTelemetry.Time(minutes).Date;

            var mapCarJob = typeof(ScsTelemetryDataReader).GetMethod("MapCarJob", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var car = scs.CarJobValues;
            SetSdk(car, "OnJob", true);
            SetSdk(car, "Delivered", true);
            SetSdk(car, "Market", "quick_job");
            SetSdk(car, "CitySourceId", "fresno");
            SetSdk(car, "Income", 2500UL);
            SetSdk(car, "DeliveryTime", new SCSTelemetry.Time(2900));
            SetSdk(car, "StartingTime", new SCSTelemetry.Time(1500));
            SetSdk(car, "DeliveredArrivalTime", new SCSTelemetry.Time(2000));
            SetSdk(car, "DeliveredRevenue", 2400L);
            SetSdk(car, "DeliveredVehicleDamage", 0.02f);
            SetSdk(car, "CancelledPenalty", 4500L);
            var raw = JObject.Parse(JsonConvert.SerializeObject(mapCarJob.Invoke(null, new object[] { car }), JsonHelper.RestSettings));
            Check((bool)raw["onJob"] && (bool)raw["delivered"] && !(bool)raw["cancelled"] && !(bool)raw["finished"] && (string)raw["market"] == "quick_job"
                  && (string)raw["citySourceId"] == "fresno" && (ulong)raw["income"] == 2500UL && (long)raw["deliveredRevenue"] == 2400L
                  && (float)raw["deliveredVehicleDamage"] == 0.02f && (long)raw["cancelledPenalty"] == 4500L, "car_job channels pass through by name");
            Check(raw["deliveryTime"].ToString(Formatting.None) == "\"0001-01-03T00:20:00Z\"" && raw["startingTime"].ToString(Formatting.None) == "\"0001-01-02T01:00:00Z\""
                  && raw["deliveredArrivalTime"].ToString(Formatting.None) == "\"0001-01-02T09:20:00Z\"" && raw["finishedTime"].Type == JTokenType.Null,
                "car_job times on the game clock, null when 0");

            var mapGameplay = typeof(ScsTelemetryDataReader).GetMethod("MapGameplay", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            SetSdk(scs.GamePlay.JobDelivered, "Started", new SCSTelemetry.Time(100));
            SetSdk(scs.GamePlay.JobDelivered, "Finished", new SCSTelemetry.Time(2000));
            SetSdk(scs.GamePlay.JobDelivered, "DeliveryTime", new SCSTelemetry.Time(300));
            SetSdk(scs.GamePlay.JobCancelled, "Started", new SCSTelemetry.Time(2600));
            SetSdk(scs.GamePlay.JobCancelled, "Finished", new SCSTelemetry.Time(2500));
            var truck = (GameplayV1)mapGameplay.Invoke(null, new object[] { scs });
            Check(truck.JobDeliveredDetails.StartedTime == At(100) && truck.JobDeliveredDetails.FinishedTime == At(2000) && truck.JobDeliveredDetails.DeliveryTime == 300,
                "job.delivered: started, finished and delivery time");
            Check(truck.JobCancelledDetails.StartedTime == At(2600) && truck.JobCancelledDetails.FinishedTime == At(2500),
                "job.cancelled: started and finished");
            SetSdk(scs.GamePlay.JobDelivered, "Started", new SCSTelemetry.Time(0));
            SetSdk(scs.GamePlay.JobCancelled, "Finished", new SCSTelemetry.Time(0));
            truck = (GameplayV1)mapGameplay.Invoke(null, new object[] { scs });
            Check(truck.JobDeliveredDetails.StartedTime == null && truck.JobCancelledDetails.FinishedTime == null, "a time of 0 is null");

            var json = JObject.Parse(JsonConvert.SerializeObject(new GameplayV1
            {
                JobDeliveredDetails = new JobDeliveredV1 { StartedTime = At(1500), FinishedTime = At(2000) },
                JobCancelledDetails = new JobCancelledV1 { FinishedTime = At(1300) },
                BusJobCancelledDetails = new JobCancelledV1()
            }, JsonHelper.RestSettings));
            Check(json["jobDeliveredDetails"]["startedTime"].ToString(Formatting.None) == "\"0001-01-02T01:00:00Z\""
                  && json["jobDeliveredDetails"]["finishedTime"].ToString(Formatting.None) == "\"0001-01-02T09:20:00Z\""
                  && json["jobCancelledDetails"]["startedTime"].Type == JTokenType.Null
                  && json["jobCancelledDetails"]["finishedTime"].ToString(Formatting.None) == "\"0001-01-01T21:40:00Z\"",
                "end event times on the game clock like deadlineTime, null when unknown");
        }

        static void BusJobPluginContract()
        {
            string header = null;
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null && header == null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "trucksim-gps-plugin", "scs-telemetry", "inc", "scs-telemetry-common.hpp");
                if (File.Exists(path))
                    header = path;
            }
            if (header == null)
            {
                Console.WriteLine("  [skip] no trucksim-gps-plugin checkout next to this repo");
                return;
            }
            string text = File.ReadAllText(header);
            Check(Regex.IsMatch(text, @"#define\s+BUS_JOB_BLOCK_NAME\s+L""Local\\\\TSGPSBusJob""") && BusJobBlockReader.MapName == "Local\\TSGPSBusJob"
                  && Regex.IsMatch(text, @"#define\s+BUS_JOB_BLOCK_SIZE\s+\(72 \* 1024\)") && BusJobBlockReader.MapSize == 72 * 1024
                  && Regex.IsMatch(text, $@"#define\s+BUS_JOB_BLOCK_CAPACITY\s+{BusJobBlockReader.Capacity}\b"), "the bus job block: same name, size and capacity");
            var events = Regex.Match(text, @"START OF 16TH ZONE AT OFFSET (\d+)[\s\S]*?struct \{([^}]*)\} busJobEvents;");
            var fields = Regex.Matches(events.Groups[2].Value, @"(\w+)(\[\d+\])?;").Cast<Match>().Select(m => m.Groups[1].Value);
            Check(events.Success && events.Groups[1].Value == "30056" && fields.SequenceEqual(new[]
                  {
                      "completedRevenue", "cancelledPenalty", "completedEarnedXp", "completedPassengerSatisfaction", "completedDistanceKm",
                      "completedDeliveryTime", "busJobCompleted", "busJobCancelled", "placeHolder"
                  }), "zone 16 at 30056 with the fields in the order SCSSdkConvert reads them");
        }
    }
}
