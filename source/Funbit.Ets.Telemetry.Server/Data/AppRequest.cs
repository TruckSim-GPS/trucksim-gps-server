using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public class AppRequest
    {
        public const string QuickSaveHeader = "X-TSGPS-Quick-Save";
        public const string SaveHeader = "X-TSGPS-Save";
        public const string SaveAfterHeader = "X-TSGPS-Save-After";
        public const string SaveSeenHeader = "X-TSGPS-Save-Seen";
        public const string ConfigHeader = "X-TSGPS-Config";
        public const string LogHeader = "X-TSGPS-Log";
        public const string LogSeenHeader = "X-TSGPS-Log-Seen";
        public const string ModuleHeader = "X-TSGPS-Module";
        public const string ProfileHeader = "X-TSGPS-Profile";
        public const string ProfileKeysHeader = "X-TSGPS-Profile-Keys";
        public const string FilesHeader = "X-TSGPS-Files";
        public const string FilesSeenHeader = "X-TSGPS-Files-Seen";
        public const string EventsSeenHeader = "X-TSGPS-Events-Seen";
        public const string InfotainmentRecipeHeader = "X-TSGPS-Infotainment-Recipe";
        public const string InfotainmentPressHeader = "X-TSGPS-Infotainment-Press";

        const int MaxConfigKeys = 32;
        const int MaxLogPatterns = 8;
        const int MaxLogPatternLength = 256;
        const int MaxModules = 8;
        const int MaxModuleLength = 64;
        const int MaxFiles = 4;
        const int MaxFileTemplateLength = 200;
        static readonly Regex FileNameRegex = new Regex(@"^[a-z0-9-]{1,32}\z", RegexOptions.Compiled);

        public string DeviceId { get; set; }
        public uint? QuickSave { get; set; }
        public List<SavePath> Save { get; set; }
        public long SaveAfter { get; set; }
        public int? SaveSeen { get; set; }
        public List<string> Config { get; set; }
        public List<string> Log { get; set; }
        public int LogSession { get; set; }
        public int LogNext { get; set; }
        public List<string> Modules { get; set; }
        public string ProfileType { get; set; }
        public string ProfileId { get; set; }
        public List<FileAsk> Files { get; set; }
        public long? EventsSession { get; set; }
        public uint EventsSeq { get; set; }
        public uint InfotainmentRecipeSerial { get; set; }
        public byte[] InfotainmentRecipe { get; set; }
        public uint InfotainmentRequest { get; set; }
        public uint InfotainmentTarget { get; set; }

        public static AppRequest From(string deviceId, Func<string, string> header)
        {
            var request = new AppRequest { DeviceId = deviceId };
            if (uint.TryParse(header(QuickSaveHeader), NumberStyles.None, CultureInfo.InvariantCulture, out uint counter))
                request.QuickSave = counter;
            var save = SavePath.ParseList(header(SaveHeader));
            if (save.Count > 0)
            {
                request.Save = save;
                long.TryParse(header(SaveAfterHeader), NumberStyles.None, CultureInfo.InvariantCulture, out long after);
                request.SaveAfter = after;
                if (int.TryParse(header(SaveSeenHeader), NumberStyles.None, CultureInfo.InvariantCulture, out int seen))
                    request.SaveSeen = seen;
            }
            var config = Split(header(ConfigHeader)).Take(MaxConfigKeys).ToList();
            if (config.Count > 0)
                request.Config = config;
            var log = Split(header(LogHeader)).Select(Uri.UnescapeDataString)
                .Where(p => p.Length <= MaxLogPatternLength).Take(MaxLogPatterns).ToList();
            if (log.Count > 0)
            {
                request.Log = log;
                var seen = (header(LogSeenHeader) ?? "").Split(':');
                if (seen.Length == 2 && int.TryParse(seen[0], out int session) && int.TryParse(seen[1], out int next))
                {
                    request.LogSession = session;
                    request.LogNext = next;
                }
            }
            var modules = Split(header(ModuleHeader))
                .Where(m => m.Length <= MaxModuleLength && m.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0).Take(MaxModules).ToList();
            if (modules.Count > 0)
                request.Modules = modules;
            var profile = (header(ProfileHeader) ?? "").Split('/');
            if (profile.Length == 2 && (profile[0] == "local" || profile[0] == "steam") && GameProfileScanner.TryDecodeHexName(profile[1]) != null)
            {
                request.ProfileType = profile[0];
                request.ProfileId = profile[1];
            }
            var files = Split(header(FilesHeader)).Select(ParseFile).Where(f => f != null)
                .GroupBy(f => f.Name).Select(g => g.First()).Take(MaxFiles).ToList();
            if (files.Count > 0)
            {
                request.Files = files;
                foreach (var seen in Split(header(FilesSeenHeader)).Select(s => s.Split(':')))
                {
                    var file = seen.Length == 3 ? files.FirstOrDefault(f => f.Name == seen[0]) : null;
                    if (file != null && int.TryParse(seen[1], out int session) && int.TryParse(seen[2], out int next))
                    {
                        file.Session = session;
                        file.Next = next;
                    }
                }
            }
            var events = (header(EventsSeenHeader) ?? "").Split(':');
            if (events.Length == 2 && long.TryParse(events[0], NumberStyles.None, CultureInfo.InvariantCulture, out long eventsSession)
                && uint.TryParse(events[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint eventsSeq))
            {
                request.EventsSession = eventsSession;
                request.EventsSeq = eventsSeq;
            }
            var recipe = (header(InfotainmentRecipeHeader) ?? "").Split(new[] { ':' }, 2);
            if (recipe.Length == 2 && uint.TryParse(recipe[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint recipeSerial) && recipeSerial != 0)
            {
                var bytes = Encoding.UTF8.GetBytes(Uri.UnescapeDataString(recipe[1]));
                if (bytes.Length > 0 && bytes.Length <= ScsTelemetryDataReader.InfotainmentRecipeSize)
                {
                    request.InfotainmentRecipeSerial = recipeSerial;
                    request.InfotainmentRecipe = bytes;
                }
            }
            var press = (header(InfotainmentPressHeader) ?? "").Split(':');
            if (press.Length == 2 && uint.TryParse(press[0], NumberStyles.None, CultureInfo.InvariantCulture, out uint pressRequest) && pressRequest != 0
                && uint.TryParse(press[1], NumberStyles.None, CultureInfo.InvariantCulture, out uint target))
            {
                request.InfotainmentRequest = pressRequest;
                request.InfotainmentTarget = target;
            }
            return request;
        }

        static FileAsk ParseFile(string entry)
        {
            var parts = entry.Split('|').Select(Uri.UnescapeDataString).ToList();
            if (parts.Count < 3 || parts.Count > 2 + MaxLogPatterns || !FileNameRegex.IsMatch(parts[0])
                || parts[1].Length > MaxFileTemplateLength || !FileLines.IsTemplate(parts[1])
                || parts.Skip(2).Any(p => p.Length == 0 || p.Length > MaxLogPatternLength))
                return null;
            return new FileAsk { Name = parts[0], Template = parts[1], Patterns = parts.Skip(2).ToList() };
        }

        static IEnumerable<string> Split(string value) =>
            (value ?? "").Split(',').Select(v => v.Trim()).Where(v => v.Length > 0);
    }

    public class FileAsk
    {
        public string Name { get; set; }
        public string Template { get; set; }
        public List<string> Patterns { get; set; }
        public int Session { get; set; }
        public int Next { get; set; }
    }
}
