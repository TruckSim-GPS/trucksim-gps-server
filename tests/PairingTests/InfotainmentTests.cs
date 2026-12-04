using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Funbit.Ets.Telemetry.Server.Data;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SCSSdkClient;

namespace PairingTests
{
    static partial class Program
    {
        class RecordingMemory : SharedMemory
        {
            public readonly List<long> Writes = new List<long>();
            public readonly List<long> Reads = new List<long>();

            public override void Write(long position, uint value)
            {
                Writes.Add(position);
                base.Write(position, value);
            }

            public override void Write(long position, byte[] bytes)
            {
                Writes.Add(position);
                base.Write(position, bytes);
            }

            public override T Read<T>(long position)
            {
                Reads.Add(position);
                return base.Read<T>(position);
            }
        }

        static AppRequest InfotainmentRequest(string recipe, string press) =>
            AppRequest.From("d1", h => h == AppRequest.InfotainmentRecipeHeader ? recipe : h == AppRequest.InfotainmentPressHeader ? press : null);

        static void InfotainmentHeaders()
        {
            const string text = "field E name\nanchor 8B {L:u32}\nvalue G X +0xC8";
            var asked = InfotainmentRequest("42:" + Uri.EscapeDataString(text), "7:2");
            Check(asked.InfotainmentRecipeSerial == 42 && asked.InfotainmentRecipe.SequenceEqual(Encoding.UTF8.GetBytes(text)), "recipe: serial and the unescaped bytes");
            Check(asked.InfotainmentRequest == 7 && asked.InfotainmentTarget == 2, "press: request id and target");
            Check(InfotainmentRequest("42:" + new string('a', 1024), null).InfotainmentRecipe?.Length == 1024, "a 1024-byte recipe is kept");

            var none = InfotainmentRequest(null, null);
            Check(none.InfotainmentRecipe == null && none.InfotainmentRecipeSerial == 0 && none.InfotainmentRequest == 0, "no headers: nothing asked");
            foreach (var wrong in new[] { "0:abc", "x:abc", "-1:abc", "abc", "42:", "42:" + new string('a', 1025), "42:" + Uri.EscapeDataString(new string('é', 513)), "4294967296:abc" })
            {
                var r = InfotainmentRequest(wrong, null);
                Check(r.InfotainmentRecipe == null && r.InfotainmentRecipeSerial == 0, "recipe ignored: " + (wrong.Length > 24 ? wrong.Substring(0, 24) + "..." : wrong));
            }
            foreach (var wrong in new[] { "0:1", "7", "7:x", "7:1:2", "-7:1", ":1", "7:", "4294967296:1" })
                Check(InfotainmentRequest(null, wrong).InfotainmentRequest == 0, "press ignored: " + wrong);
        }

        static void InfotainmentZoneWrites()
        {
            string name = "Local\\TSGPSTelemetryTest" + Guid.NewGuid().ToString("N");
            var memory = new RecordingMemory();
            memory.Connect(name);
            try
            {
                using (var map = MemoryMappedFile.OpenExisting(name))
                using (var view = map.CreateViewAccessor(0, 32 * 1024))
                {
                    const long zone = ScsTelemetryDataReader.InfotainmentOffset;
                    byte[] recipe = Encoding.UTF8.GetBytes("field E name\nanchor 8B");
                    string escaped = Uri.EscapeDataString(Encoding.UTF8.GetString(recipe));
                    var both = InfotainmentRequest("42:" + escaped, "7:2");

                    Check(ScsTelemetryDataReader.InfotainmentFor(memory, both, 16) == null && memory.Writes.Count == 0, "plugin revision 16: no object, nothing written");

                    Check(ScsTelemetryDataReader.InfotainmentFor(memory, both, 17) != null, "plugin revision 17: an object");
                    Check(memory.Writes.SequenceEqual(new[] { zone + 64, zone + 4, zone, zone + 12, zone + 8 }),
                          "bytes, length, serial, then target, request: " + string.Join(",", memory.Writes.Select(w => w - zone)));
                    var bytes = new byte[recipe.Length];
                    view.ReadArray(zone + 64, bytes, 0, bytes.Length);
                    Check(bytes.SequenceEqual(recipe) && view.ReadUInt32(zone + 4) == recipe.Length && view.ReadUInt32(zone) == 42
                          && view.ReadUInt32(zone + 12) == 2 && view.ReadUInt32(zone + 8) == 7, "the zone holds what was asked");

                    memory.Writes.Clear();
                    ScsTelemetryDataReader.InfotainmentFor(memory, both, 17);
                    Check(memory.Writes.SequenceEqual(new[] { zone + 64, zone + 4, zone }), "same serial while status reads 0: the recipe again, the same request not");

                    view.Write(zone + 16, 2u);
                    memory.Writes.Clear();
                    ScsTelemetryDataReader.InfotainmentFor(memory, both, 17);
                    Check(memory.Writes.Count == 0, "same serial and request with a non-zero status: nothing written");

                    memory.Writes.Clear();
                    ScsTelemetryDataReader.InfotainmentFor(memory, InfotainmentRequest("43:" + escaped, "8:0"), 17);
                    Check(memory.Writes.SequenceEqual(new[] { zone + 64, zone + 4, zone, zone + 12, zone + 8 }) && view.ReadUInt32(zone) == 43
                          && view.ReadUInt32(zone + 8) == 8 && view.ReadUInt32(zone + 12) == 0, "a new serial and a new request id are written");

                    view.Write(zone, 0u);
                    memory.Writes.Clear();
                    ScsTelemetryDataReader.InfotainmentFor(memory, InfotainmentRequest("43:" + escaped, null), 17);
                    Check(memory.Writes.SequenceEqual(new[] { zone + 64, zone + 4, zone }), "a zeroed serial: the recipe again");

                    memory.Writes.Clear();
                    ScsTelemetryDataReader.InfotainmentFor(memory, null, 17);
                    Check(memory.Writes.Count == 0, "no request: nothing written");

                    uint[] plugin = { 2, 43, 0xFFFFFFFF, 3, 4, 9, 8, 1 };
                    for (int i = 0; i < plugin.Length; i++)
                        view.Write(zone + 16 + i * 4, plugin[i]);
                    memory.Reads.Clear();
                    var read = ScsTelemetryDataReader.InfotainmentFor(memory, null, 17);
                    Check(read.Status == 2 && read.StatusSerial == 43 && read.Page == 0xFFFFFFFF && read.Pages == 3 && read.TruckConfigCount == 4
                          && read.PressCount == 9 && read.RequestAck == 8 && read.RequestResult == 1, "the plugin's fields as they are");
                    Check(memory.Reads.Skip(memory.Reads.Count - 2).SequenceEqual(new[] { zone + 40, zone + 44 }), "requestAck read before requestResult");
                }
            }
            finally
            {
                memory.Disconnect();
            }
        }

        static void InfotainmentJson()
        {
            var empty = JObject.Parse(JsonConvert.SerializeObject(new TelemetryV1(), JsonHelper.RestSettings));
            Check(empty["infotainment"]?.Type == JTokenType.Null, "null without the plugin revision");

            var telemetry = new TelemetryV1
            {
                Infotainment = new InfotainmentV1
                {
                    Status = 2, StatusSerial = 123, Page = 0xFFFFFFFF, Pages = 2, TruckConfigCount = 4, PressCount = 7, RequestAck = 3, RequestResult = 1
                }
            };
            var json = (JObject)JObject.Parse(JsonConvert.SerializeObject(telemetry, JsonHelper.RestSettings))["infotainment"];
            Check(json.Properties().Select(p => p.Name).SequenceEqual(new[]
                  {
                      "status", "statusSerial", "page", "pages", "truckConfigCount", "pressCount", "requestAck", "requestResult"
                  }), "keys: " + json.ToString(Formatting.None));
            Check((uint)json["status"] == 2 && (uint)json["statusSerial"] == 123 && json["page"].ToString(Formatting.None) == "4294967295"
                  && (uint)json["pages"] == 2 && (uint)json["truckConfigCount"] == 4 && (uint)json["pressCount"] == 7
                  && (uint)json["requestAck"] == 3 && (uint)json["requestResult"] == 1, "raw u32 values");
        }

        static void InfotainmentPluginContract()
        {
            var fields = typeof(InfotainmentZone).GetFields().OrderBy(f => (int)Marshal.OffsetOf(typeof(InfotainmentZone), f.Name)).ToList();
            int Offset(string field) => (int)Marshal.OffsetOf(typeof(InfotainmentZone), field);
            Check(ScsTelemetryDataReader.InfotainmentOffset == 30736 && ScsTelemetryDataReader.InfotainmentRecipeOffset == 30736 + 64
                  && ScsTelemetryDataReader.InfotainmentRecipeSize == 1024 && ScsTelemetryDataReader.InfotainmentPluginRevision == 17
                  && ScsTelemetryDataReader.InfotainmentRecipeOffset + 1024 <= 32 * 1024, "zone at 30736, recipe at +64, 1024 bytes, plugin revision 17");
            Check(Marshal.SizeOf(typeof(InfotainmentZone)) == 48 && Offset("RecipeLength") == 4 && Offset("Request") == 8 && Offset("Target") == 12
                  && Offset("Status") == 16 && Offset("RequestAck") == 40 && Offset("RequestResult") == 44, "twelve 4-byte fields");

            string header = null, source = null;
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null && header == null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "trucksim-gps-plugin", "scs-telemetry", "inc", "scs-telemetry-common.hpp");
                if (File.Exists(path))
                {
                    header = path;
                    source = Path.Combine(dir.FullName, "trucksim-gps-plugin", "scs-telemetry", "src", "scs_infotainment.cpp");
                }
            }
            if (header == null)
            {
                Console.WriteLine("  [skip] no trucksim-gps-plugin checkout next to this repo");
                return;
            }
            string text = File.ReadAllText(header), code = File.ReadAllText(source);
            var revision = Regex.Match(text, @"#define\s+PLUGIN_REVID\s+(\d+)");
            Check(revision.Success && int.Parse(revision.Groups[1].Value) >= ScsTelemetryDataReader.InfotainmentPluginRevision
                  && Regex.IsMatch(text, $@"#define\s+SCS_INFOTAINMENT_OFFSET\s+{ScsTelemetryDataReader.InfotainmentOffset}\b")
                  && Regex.IsMatch(text, $@"#define\s+SCS_INFOTAINMENT_RECIPE_SIZE\s+{ScsTelemetryDataReader.InfotainmentRecipeSize}\b")
                  && code.Contains("offsetof(scsInfotainment_t, recipe) == 64"), "the plugin header: the same offset, recipe size and position, a revision the server accepts");
            var names = Regex.Matches(Regex.Match(text, @"typedef struct \{([^}]*)\} scsInfotainment_t;").Groups[1].Value, @"unsigned int (\w+);")
                .Cast<Match>().Select(m => m.Groups[1].Value.ToLowerInvariant());
            Check(names.SequenceEqual(fields.Select(f => f.Name.ToLowerInvariant())), "the plugin header has the same zone fields in the same order");
        }
    }
}
