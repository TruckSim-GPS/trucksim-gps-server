using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Funbit.Ets.Telemetry.Server.Data;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PairingTests
{
    static partial class Program
    {
        static void QuickSaveContract()
        {
            var fields = typeof(QuickSaveZone).GetFields().OrderBy(f => (int)Marshal.OffsetOf(typeof(QuickSaveZone), f.Name)).ToList();
            Check(ScsTelemetryDataReader.QuickSaveOffset == 30720 && ScsTelemetryDataReader.QuickSavePluginRevision == 14, "zone at 30720, plugin revision 14");
            Check(Marshal.SizeOf(typeof(QuickSaveZone)) == 16 && fields.Select(f => (int)Marshal.OffsetOf(typeof(QuickSaveZone), f.Name)).SequenceEqual(new[] { 0, 4, 8, 12 })
                  && ScsTelemetryDataReader.QuickSaveOffset + 16 <= 32 * 1024, "four 4-byte fields that fit the 32 KB map");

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
            var revision = Regex.Match(text, @"#define\s+PLUGIN_REVID\s+(\d+)");
            Check(revision.Success && int.Parse(revision.Groups[1].Value) >= ScsTelemetryDataReader.QuickSavePluginRevision
                  && Regex.IsMatch(text, $@"#define\s+SCS_GPS_SYNC_OFFSET\s+{ScsTelemetryDataReader.QuickSaveOffset}\b"), "the plugin header: the same offset, a revision the server accepts");
            var names = Regex.Matches(Regex.Match(text, @"typedef struct \{([^}]*)\} scsGpsSync_t;").Groups[1].Value, @"unsigned int (\w+);")
                .Cast<Match>().Select(m => m.Groups[1].Value.ToLowerInvariant());
            Check(names.SequenceEqual(fields.Select(f => f.Name.ToLowerInvariant())), "the plugin header has the same zone fields in the same order");
        }

        const string SampleSave = @"SiiNunit
{
garage : _nameless.10 {
 vehicles: 3
 vehicles[0]: _nameless.20
 vehicles[1]: null
 vehicles[2]: _nameless.22
 drivers: 0
 owner: _nameless.30
 name: ""North""
 manager: _nameless.77
}

vehicle : _nameless.20 {
 plate: AB1
 position: (&c6c6c000, 10, -20)
 trailer: _nameless.40
}

vehicle : _nameless.22 {
 plate: CD2
 position: (1, 2, 3)
 trailer: null
}

trailer : _nameless.40 {
 cargo: cargo.logs
}

driver : _nameless.30 {
 skills[]: 1
 skills[]: 4
}

garage : _nameless.11 {
 name: ""South""
}
}
";

        static JObject ReadSample(string text, params string[] paths)
        {
            using (var reader = new StringReader(text))
                return SaveReader.Read(reader, paths.Select(SavePath.Parse).ToList());
        }

        static void SaveReading()
        {
            Check(SavePath.Parse("garage.vehicles>trailer>cargo") is SavePath hops && hops.Unit == "garage" && hops.Steps.SequenceEqual(new[] { "vehicles", "trailer" })
                  && hops.Keys.SequenceEqual(new[] { "cargo" }), "a path: unit type, keys to follow, the key read");
            Check(SavePath.Parse("garage.vehicles>plate,trailer").Keys.Length == 2, "the last step may read several keys");
            Check(new[] { "garage", "garage.", ".name", "garage.a,b>c", "garage.na me", "garage.name>", "" }.All(p => SavePath.Parse(p) == null), "malformed paths are refused");
            Check(SavePath.ParseList("garage.name; bad path ;vehicle.plate").Select(p => p.Text).SequenceEqual(new[] { "garage.name", "vehicle.plate" }), "a list keeps the valid paths");

            var values = ReadSample(SampleSave, "garage.vehicles>position", "garage.vehicles>plate,trailer", "garage.vehicles>trailer>cargo",
                "garage.owner>skills", "garage.name", "garage.drivers>plate", "garage.manager>plate", "depot.name", "vehicle.plate");
            Check(values["garage.vehicles>position"].ToString(Formatting.None) == "[\"(&c6c6c000, 10, -20)\",null,\"(1, 2, 3)\"]",
                "an array of ids followed to each unit, raw values, null ids stay null");
            Check(values["garage.vehicles>plate,trailer"].ToString(Formatting.None)
                  == "[{\"plate\":\"AB1\",\"trailer\":\"_nameless.40\"},null,{\"plate\":\"CD2\",\"trailer\":null}]", "several keys read as an object per unit");
            Check(values["garage.vehicles>trailer>cargo"].ToString(Formatting.None) == "[\"cargo.logs\",null,null]", "two hops");
            Check(values["garage.owner>skills"].ToString(Formatting.None) == "[\"1\",\"4\"]", "an array written with []");
            Check((string)values["garage.name"] == "\"North\"", "the first unit of the type, the value as written");
            Check(values["garage.drivers>plate"].Type == JTokenType.Null && values["garage.manager>plate"].Type == JTokenType.Null,
                "an empty array or an id with no unit: null");
            Check(values["depot.name"].Type == JTokenType.Null && (string)values["vehicle.plate"] == "AB1", "no unit of the type: null");

            int lastUnit = SampleSave.IndexOf("driver : _nameless.30", StringComparison.Ordinal);
            Check(Throws(() => ReadSample(SampleSave.Substring(0, lastUnit), "garage.name")), "a save cut after one of its units (caught mid-write) is rejected");
            Check(Throws(() => ReadSample(SampleSave.TrimEnd().TrimEnd('}'), "garage.name")), "a save without its closing brace is rejected");
            Check(ReadSample("garbage\n}\n", "garage.name")["garage.name"].Type == JTokenType.Null, "unreadable text: nothing found");

            var loop = "SiiNunit\n{\nring : _nameless.1 {\n next: 40\n" + string.Concat(Enumerable.Range(0, 40).Select(i => $" next[{i}]: _nameless.1\n")) + "}\n}\n";
            Check(ReadSample(loop, "ring.next>next")["ring.next>next"].Count() == 40, "ids that lead back to their own unit are followed");
            Check(Throws(() => ReadSample(loop, "ring.next>next>next>next>next")), "a path that reaches too many values is refused");
            Check(SavePath.Parse("a.b>c>d>e>f>g>h>i") != null && SavePath.Parse("a.b>c>d>e>f>g>h>i>j") == null, "at most 8 steps");
            Check(SavePath.ParseList(string.Join(";", Enumerable.Range(0, 40).Select(i => "garage.k" + i))).Count == 32, "at most 32 paths");
        }

        static void AppRequestHeaders()
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var empty = AppRequest.From("d1", name => headers.TryGetValue(name, out var v) ? v : null);
            Check(empty.QuickSave == null && empty.Save == null && empty.Config == null && empty.Log == null, "no headers: nothing asked");

            headers["X-TSGPS-Quick-Save"] = "7";
            headers["X-TSGPS-Save"] = "garage.name;vehicle.plate";
            headers["X-TSGPS-Save-After"] = "1794979343000";
            headers["X-TSGPS-Save-Seen"] = "42";
            headers["X-TSGPS-Config"] = "r_fullscreen, g_lang";
            headers["X-TSGPS-Log"] = Uri.EscapeDataString(@"^\[sys\] (.+)$") + "," + Uri.EscapeDataString("a,b");
            headers["X-TSGPS-Log-Seen"] = "5:12";
            var asked = AppRequest.From("d1", name => headers.TryGetValue(name, out var v) ? v : null);
            Check(asked.DeviceId == "d1" && asked.QuickSave == 7 && asked.Save.Count == 2 && asked.SaveAfter == 1794979343000 && asked.SaveSeen == 42,
                "counter, paths, after and seen");
            Check(asked.Config.SequenceEqual(new[] { "r_fullscreen", "g_lang" }) && asked.Log.SequenceEqual(new[] { @"^\[sys\] (.+)$", "a,b" })
                  && asked.LogSession == 5 && asked.LogNext == 12, "config keys, decoded patterns and the log cursor");
            headers["X-TSGPS-Profile"] = "steam/4D79";
            var profile = AppRequest.From(null, name => headers.TryGetValue(name, out var v) ? v : null);
            Check(profile.ProfileType == "steam" && profile.ProfileId == "4D79", "the profile named: type and hex id");
            foreach (var wrong in new[] { "other/4D79", "local/../x", "local/4D7", "local" })
            {
                headers["X-TSGPS-Profile"] = wrong;
                Check(AppRequest.From(null, name => headers.TryGetValue(name, out var v) ? v : null).ProfileId == null, "a malformed profile is ignored: " + wrong);
            }
            headers.Remove("X-TSGPS-Profile");

            headers["X-TSGPS-Quick-Save"] = "-1";
            headers["X-TSGPS-Config"] = string.Join(",", Enumerable.Range(0, 50).Select(i => "k" + i));
            headers["X-TSGPS-Log"] = new string('x', 300);
            var bad = AppRequest.From(null, name => headers.TryGetValue(name, out var v) ? v : null);
            Check(bad.QuickSave == null && bad.Config.Count == 32 && bad.Log == null, "a bad counter, too many keys and too long a pattern are dropped");
        }

        static void GameLogFiltering()
        {
            var headers = new Dictionary<string, string> { ["X-TSGPS-Log"] = Uri.EscapeDataString(@"\[sys\] mode (\w+)") };
            AppRequest Request(string seen = null)
            {
                headers["X-TSGPS-Log-Seen"] = seen;
                return AppRequest.From("d1", name => headers.TryGetValue(name, out var v) ? v : null);
            }

            GameLogFilter.Reset();
            GameLogFilter.Asked(Request());
            Check(GameLogFilter.TakeRescan() && !GameLogFilter.TakeRescan(), "a new pattern asks once for the log from its start");
            GameLogFilter.Add(new[] { "00:00:01.000 : [sys] mode alpha", "00:00:02.000 : [ui] other", "00:00:03.000 : [sys] mode beta" });
            var first = GameLogFilter.LinesFor(Request());
            Check(first.Lines.SequenceEqual(new[] { "00:00:01.000 : [sys] mode alpha", "00:00:03.000 : [sys] mode beta" }) && first.Next == 2, "only matching lines");
            GameLogFilter.Add(new[] { "00:00:04.000 : [sys] mode gamma" });
            var next = GameLogFilter.LinesFor(Request(first.Session + ":" + first.Next));
            Check(next.Session == first.Session && next.Lines.SequenceEqual(new[] { "00:00:04.000 : [sys] mode gamma" }) && next.Next == 3, "after the cursor only the new ones");
            Check(!first.More && !next.More, "everything sent: no more");
            GameLogFilter.Add(Enumerable.Range(0, 250).Select(i => "00:00:05.000 : [sys] mode m" + i));
            var page = GameLogFilter.LinesFor(Request(next.Session + ":" + next.Next));
            var rest = GameLogFilter.LinesFor(Request(page.Session + ":" + page.Next));
            Check(page.Lines.Count == 200 && page.More && rest.Lines.Count == 50 && !rest.More, "at most 200 lines a reply, and more says the rest waits");
            next = rest;
            Check(GameLogFilter.LinesFor(Request(next.Session + ":" + next.Next)).Lines.Count == 0, "nothing new: no lines");
            var other = GameLogFilter.LinesFor(Request("1:0"));
            Check(other.Lines.Count == 200 && other.Lines[0] == "00:00:01.000 : [sys] mode alpha" && other.More, "another session's cursor: from the first line kept");

            GameLogFilter.Asked(Request());
            Check(!GameLogFilter.TakeRescan(), "the same pattern again: no rescan");
            headers["X-TSGPS-Log"] += "," + Uri.EscapeDataString(@"\[ui\]");
            GameLogFilter.Asked(Request());
            Check(GameLogFilter.TakeRescan() && GameLogFilter.LinesFor(Request()).Session != first.Session, "a new pattern: a new session read from the start");
            GameLogFilter.Reset();
            Check(GameLogFilter.LinesFor(Request()).Lines.Count == 0, "a new game log starts empty");

            headers["X-TSGPS-Log"] = Uri.EscapeDataString("(a+)+$");
            GameLogFilter.Asked(Request());
            GameLogFilter.TakeRescan();
            GameLogFilter.Add(new[] { new string('a', 40) + "!", new string('a', 40) + "?" });
            Check(GameLogFilter.LinesFor(Request()).Lines.Count == 0, "a pattern that runs too long matches nothing");
            GameLogFilter.Asked(Request());
            Check(!GameLogFilter.TakeRescan(), "and is dropped for good: asking again starts no rescan");
            headers["X-TSGPS-Log"] = string.Join(",", Enumerable.Range(0, 12).Select(i => Uri.EscapeDataString("^p" + i + "$")));
            GameLogFilter.Asked(Request());
            GameLogFilter.TakeRescan();
            GameLogFilter.Add(new[] { "p11" });
            Check(GameLogFilter.LinesFor(Request()).Lines.Count == 0, "at most 8 patterns at once");
        }

        static void GameLogTail()
        {
            var headers = new Dictionary<string, string> { ["X-TSGPS-Log"] = Uri.EscapeDataString(@"^\S+ : \[b\]") };
            var request = AppRequest.From("d1", name => headers.TryGetValue(name, out var v) ? v : null);
            string log = Path.Combine(Path.GetTempPath(), "tsgps-log-" + Guid.NewGuid().ToString("N") + ".txt");
            const string head = "************ : log created on : Wednesday November 18 2026 @ 03:04:21\n";
            try
            {
                GameLogReader.ResetForTest();
                ((System.Collections.IDictionary)typeof(GameLogFilter).GetField("Patterns", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null)).Clear();
                GameLogFilter.Asked(request);
                File.WriteAllText(log, head + "00:00:01.000 : [a] one\r\n00:00:02.000 : [b] two\r\n00:00:03.000 : [b] thr");
                GameLogReader.ReadLog(log, new DateTime(2026, 11, 18, 3, 4, 30));
                Check(GameLogFilter.LinesFor(request).Lines.Count == 0, "a log created before the game process started is not read");
                GameLogReader.ReadLog(log, new DateTime(2026, 11, 18, 3, 4, 20));
                Check(GameLogFilter.LinesFor(request).Lines.SequenceEqual(new[] { "00:00:02.000 : [b] two" }), "complete matching lines, without the line end");
                File.AppendAllText(log, "ee\n00:00:04.000 : [b] four\n");
                GameLogReader.ReadLog(log);
                var lines = GameLogFilter.LinesFor(request);
                Check(lines.Lines.SequenceEqual(new[] { "00:00:02.000 : [b] two", "00:00:03.000 : [b] three", "00:00:04.000 : [b] four" }), "a line split across reads arrives whole");
                File.WriteAllText(log, head + "00:00:01.000 : [b] new\n");
                GameLogReader.ReadLog(log);
                var fresh = GameLogFilter.LinesFor(request);
                Check(fresh.Session != lines.Session && fresh.Lines.SequenceEqual(new[] { "00:00:01.000 : [b] new" }), "a shorter log is a new one: a new session");
                headers["X-TSGPS-Log"] += "," + Uri.EscapeDataString(@"\[a\]");
                request = AppRequest.From("d1", name => headers.TryGetValue(name, out var v) ? v : null);
                File.AppendAllText(log, "00:00:02.000 : [a] later\n");
                GameLogFilter.Asked(request);
                GameLogReader.ReadLog(log);
                Check(GameLogFilter.LinesFor(request).Lines.SequenceEqual(new[] { "00:00:01.000 : [b] new", "00:00:02.000 : [a] later" }), "a new pattern reads the log again from its start");
            }
            finally
            {
                GameLogReader.ResetForTest();
                File.Delete(log);
            }
        }

        static void GameModuleProbe()
        {
            using (var process = System.Diagnostics.Process.GetCurrentProcess())
            {
                var found = GameModules.Probe(process, new HashSet<string>(new[] { "KERNEL32.dll", "absent-module.dll" }, StringComparer.OrdinalIgnoreCase));
                Check(found.Count == 1 && found.Keys.Single().Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase) && found.Values.Single().Length > 0,
                    "a loaded module by name, any case, with its file version; an absent one is not listed");
                var headers = new Dictionary<string, string> { ["X-TSGPS-Module"] = "kernel32.dll, absent-module.dll, bad/name.dll" };
                var request = AppRequest.From("d1", name => headers.TryGetValue(name, out var v) ? v : null);
                Check(request.Modules.SequenceEqual(new[] { "kernel32.dll", "absent-module.dll" }), "module names: plain file names only");
                GameModules.Reset();
                GameModules.Asked(request);
                Check(GameModules.For(request).Count == 0, "nothing loaded before a probe");
                GameModules.Poll("ets2", process);
                var answer = GameModules.For(request);
                Check(answer.Count == 1 && answer["kernel32.dll"] != null, "after a probe: the loaded names asked");
                GameModules.Reset();
                Check(GameModules.For(request).Count == 0, "a new game process starts empty");
                Check(GameModules.For(AppRequest.From("d1", name => null)) == null, "null when not asked");
            }
        }

        static void ProfileConfig()
        {
            const string config = "# prism3d variable config data\r\n\r\nuset s_reverb_world \"1\"\r\nuset g_lang \"en_us\"\r\n  uset r_mode \"\"\r\nuset broken\r\n";
            var values = ProfileWatcher.ParseConfig(new StringReader(config));
            Check(values.Count == 3 && values["s_reverb_world"] == "1" && values["g_lang"] == "en_us" && values["r_mode"] == "", "every uset line, values as written");
        }

        static void SaveJson()
        {
            var empty = JObject.Parse(JsonConvert.SerializeObject(new TelemetryV1(), JsonHelper.RestSettings));
            Check(empty["save"]?.Type == JTokenType.Null && empty["config"]?.Type == JTokenType.Null && empty["log"]?.Type == JTokenType.Null, "null when not asked");

            var telemetry = new TelemetryV1
            {
                Save = new SaveV1
                {
                    Now = 1794979343000,
                    Profile = "local/4D79",
                    QuickSave = new QuickSaveV1 { Counter = 3, PressRequest = 17, PressAck = 17, PressCount = 15, InputActive = true },
                    Read = new SaveReadV1 { Id = 9, Slot = "autosave", Time = 1794979300000, Values = ReadSample(SampleSave, "Garage.name") }
                },
                Config = new JObject { ["G_Lang"] = "en_us" },
                Log = new LogV1 { Session = 4, Next = 2, Lines = new List<string> { "a" } }
            };
            var json = JObject.Parse(JsonConvert.SerializeObject(telemetry, JsonHelper.RestSettings));
            var save = json["save"];
            Check((long)save["now"] == 1794979343000 && (string)save["profile"] == "local/4D79" && (uint)save["quickSave"]["pressCount"] == 15
                  && (bool)save["quickSave"]["inputActive"] && (int)save["read"]["id"] == 9 && (string)save["read"]["slot"] == "autosave", "save block in camelCase");
            Check(save["read"]["values"]["Garage.name"] != null && json["config"]["G_Lang"] != null, "keys of values and config stay as asked");
            Check((int)json["log"]["next"] == 2 && json["log"]["lines"].Count() == 1, "log block");
            Check(save["read"]["decode"].Type == JTokenType.Null && save["failedRead"].Type == JTokenType.Null, "decode and failedRead null after a clean read");

            Check(SaveWatcher.DecodeOf(DecodeReport(Assemble(BsiiBlocks(false)))) == null, "no decode block for a clean read");
            telemetry.Save.Read.Decode = SaveWatcher.DecodeOf(DecodeReport(Assemble(BsiiBlocks(true))));
            telemetry.Save.FailedRead = SaveWatcher.FailedReadOf(@"C:\Users\a\Documents\Euro Truck Simulator 2\profiles\4D79\save\autosave\game.sii",
                new DateTime(2026, 11, 29, 10, 0, 0, DateTimeKind.Utc), new InvalidDataException("The save ends before its closing brace"));
            json = JObject.Parse(JsonConvert.SerializeObject(telemetry, JsonHelper.RestSettings));
            var decode = json["save"]["read"]["decode"];
            var first = decode["unknownTypes"][0];
            Check((string)first["type"] == "0x45" && (string)first["unit"] == "item" && (string)first["field"] == "extra" && (string)first["readAs"] == "12 bytes"
                  && decode["unknownTypes"].Count() == 2 && (int)decode["skippedBytes"] == 0 && (int)decode["skippedSpans"] == 0, "decode block: " + decode.ToString(Formatting.None));
            var failed = json["save"]["failedRead"];
            Check((string)failed["slot"] == "autosave" && (long)failed["time"] == 1795946400000 && (string)failed["error"] == "InvalidDataException"
                  && ((JObject)failed).Count == 3, "failedRead block, the exception type only: " + failed.ToString(Formatting.None));
            Check((int)json["serverVersion"] == 8, "protocol version 8");
            var appVersion = typeof(TelemetryV1).Assembly.GetName().Version;
            Check((string)json["serverAppVersion"] == $"{appVersion.Major}.{appVersion.Minor}.{appVersion.Build}", "app version: " + json["serverAppVersion"]);
        }
    }
}
