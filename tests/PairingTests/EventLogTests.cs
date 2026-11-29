using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Funbit.Ets.Telemetry.Server.Data;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PairingTests
{
    static partial class Program
    {
        static void EventBlock()
        {
            string name = "Local\\TSGPSEventsTest" + Guid.NewGuid().ToString("N");
            using (var reader = new EventLogReader(name))
            using (var map = MemoryMappedFile.OpenExisting(name))
            using (var view = map.CreateViewAccessor(0, EventLogReader.MapSize))
            {
                Check(reader.Read(0, 0) == null, "a block never written reads as null");

                view.Write(0, EventLogReader.Version);
                view.Write(4, (uint)EventLogReader.Capacity);
                view.Write(16, 1700000000000L);
                for (uint seq = 1; seq <= 3; seq++)
                    WriteEntry(view, seq, seq == 2 ? "player.fined" : seq == 3 ? "config.bus_job" : "config.job", seq == 2 ? new[] { ("fine.offence", "speeding"), ("fine.amount", "300") }
                        : seq == 3 ? new[] { ("source_stop.departure_time.planned", "106160") } : new (string, string)[0]);
                view.Write(8, 3u);

                var all = reader.Read(0, 0);
                Check(all.Session == 1700000000000L && all.Entries.Select(e => e.Seq).SequenceEqual(new uint[] { 1, 2, 3 }), "another session: the whole ring");
                var fine = all.Entries[1];
                Check(fine.Kind == "player.fined" && fine.Utc == 1700000000002L && fine.GameTime == 602 && fine.X == 2.5 && fine.Z == -7.25
                      && (string)fine.Attributes["fine.offence"] == "speeding" && (string)fine.Attributes["fine.amount"] == "300", "an entry's fields and attributes");
                Check((string)all.Entries[2].Attributes["source_stop.departure_time.planned"] == "106160", "a long SDK attribute name is kept whole");
                Check(reader.Read(1700000000000L, 2).Entries.Single().Seq == 3, "the same session: only the entries after the seen one");
                Check(reader.Read(1700000000000L, 3).Entries.Count == 0, "nothing new");
                Check(reader.Read(1700000000000L, 9).Entries.Count == 3, "a seen number beyond the last: the whole ring");

                view.Write(EventLogReader.HeaderSize + EventLogReader.EntrySize, 0u);
                Check(reader.Read(0, 0).Entries.Select(e => e.Seq).SequenceEqual(new uint[] { 1, 3 }), "an entry being written is left out");

                for (uint seq = 4; seq <= EventLogReader.Capacity + 5; seq++)
                    WriteEntry(view, seq, "player.tollgate.paid", new[] { ("pay.amount", "12") });
                view.Write(8, (uint)EventLogReader.Capacity + 5);
                var wrapped = reader.Read(0, 0).Entries;
                Check(wrapped.Count == EventLogReader.Capacity && wrapped.First().Seq == 6 && wrapped.Last().Seq == EventLogReader.Capacity + 5,
                      "a ring that wrapped keeps its newest entries");

                string json = JsonConvert.SerializeObject(new TelemetryV1 { Events = reader.Read(1700000000000L, (uint)EventLogReader.Capacity + 4) }, JsonHelper.RestSettings);
                var entry = JObject.Parse(json)["events"]["entries"].Single();
                Check(entry["kind"].ToString() == "player.tollgate.paid" && entry["attributes"]["pay.amount"].ToString() == "12"
                      && entry["gameTime"] != null && entry["utc"] != null, "json keys");
            }

            var request = AppRequest.From("d1", h => h == AppRequest.EventsSeenHeader ? "1700000000000:42" : null);
            Check(request.EventsSession == 1700000000000L && request.EventsSeq == 42, "the seen header");
            Check(AppRequest.From("d1", h => null).EventsSession == null && AppRequest.From("d1", h => h == AppRequest.EventsSeenHeader ? "x:1" : null).EventsSession == null,
                  "no or a malformed header: no events asked");
        }

        static void WriteEntry(MemoryMappedViewAccessor view, uint seq, string kind, (string name, string value)[] attributes)
        {
            long at = EventLogReader.HeaderSize + (long)((seq - 1) % EventLogReader.Capacity) * EventLogReader.EntrySize;
            view.Write(at, 0u);
            view.Write(at + 4, (uint)attributes.Length);
            view.Write(at + 8, 1700000000000L + seq);
            view.Write(at + 16, 600u + seq);
            view.Write(at + 24, 2.5);
            view.Write(at + 32, -7.25);
            WriteText(view, at + 40, kind, 32);
            for (int i = 0; i < attributes.Length; i++)
            {
                WriteText(view, at + 72 + i * (EventLogReader.NameSize + EventLogReader.ValueSize), attributes[i].name, EventLogReader.NameSize);
                WriteText(view, at + 72 + i * (EventLogReader.NameSize + EventLogReader.ValueSize) + EventLogReader.NameSize, attributes[i].value, EventLogReader.ValueSize);
            }
            view.Write(at, seq);
        }

        static void WriteText(MemoryMappedViewAccessor view, long at, string text, int size)
        {
            var bytes = new byte[size];
            Encoding.UTF8.GetBytes(text, 0, text.Length, bytes, 0);
            view.WriteArray(at, bytes, 0, size);
        }

        static void EventBlockPluginContract()
        {
            string header = null, source = null;
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null && header == null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "trucksim-gps-plugin", "scs-telemetry", "inc", "scs-telemetry-common.hpp");
                if (File.Exists(path))
                {
                    header = path;
                    source = Path.Combine(dir.FullName, "trucksim-gps-plugin", "scs-telemetry", "src", "scs_sdk115.cpp");
                }
            }
            if (header == null)
            {
                Console.WriteLine("  [skip] no trucksim-gps-plugin checkout next to this repo");
                return;
            }
            string text = File.ReadAllText(header), code = File.ReadAllText(source);
            Check(Regex.IsMatch(text, @"#define\s+EVENT_LOG_NAME\s+L""Local\\\\TSGPSEvents""") && EventLogReader.MapName == "Local\\TSGPSEvents"
                  && Regex.IsMatch(text, $@"#define\s+EVENT_LOG_CAPACITY\s+{EventLogReader.Capacity}\b")
                  && Regex.IsMatch(text, $@"#define\s+EVENT_LOG_ATTRIBUTES\s+{EventLogReader.Attributes}\b"), "the event block: same name, capacity and attributes");
            Check(code.Contains($"sizeof(scsEventEntry_t) == {EventLogReader.EntrySize}") && code.Contains($"offsetof(eventLogBlock_t, entries) == {EventLogReader.HeaderSize}"),
                  "the same entry size and header size");
        }
    }
}
