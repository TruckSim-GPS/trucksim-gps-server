using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Funbit.Ets.Telemetry.Server.Helpers;
using Microsoft.Win32;

namespace Funbit.Ets.Telemetry.Server.Data
{
    /// <summary>
    /// Resolves the folder a game passes as -homedir, which replaces Documents for its
    /// profiles, mods and logs. The running game's command line wins; without it, the
    /// Steam launch options of the active Steam user. Null means the game uses Documents.
    /// A game run by another Windows user than this process keeps its files in that user's Documents.
    /// </summary>
    public static class GameHomeResolver
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const string ProfileList = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
        const string ShellFolders = @"Software\Microsoft\Windows\CurrentVersion\Explorer\";

        static readonly ConcurrentDictionary<string, string> HomeDirs = new ConcurrentDictionary<string, string>();

        static volatile Tuple<string, string> _gameUser;
        static volatile string _gameTemp;

        public static string GetHomeDir(string game)
        {
            string dir = HomeDirs.GetOrAdd(game, g => FromSteamLaunchOptions(g) ?? "");
            return dir.Length > 0 ? dir : null;
        }

        public static string GetDocuments(string game) =>
            GetHomeDir(game) ?? _gameUser?.Item2 ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

        public static string GetTemp() => _gameUser == null ? Path.GetTempPath() : _gameTemp;

        public static void ResolveFromRunningGame(string game)
        {
            string commandLine = null, sid = null;
            bool elevated = IsElevated(game);
            try
            {
                ReadGameProcess(game, elevated, out commandLine, out sid);
            }
            catch (Exception ex)
            {
                Log.Warn($"[{game}] Could not read the game process", ex);
            }
            try
            {
                _gameUser = elevated ? FindGameUser(game, sid) : null;
            }
            catch (Exception ex)
            {
                _gameUser = null;
                Log.Warn($"[{game}] Could not find the game's Windows user", ex);
            }
            var user = _gameUser;
            _gameTemp = user == null ? null : TempFor(user.Item1, game);
            if (user != null)
                Log.InfoFormat("[{0}] Game runs as another Windows user; their documents: {1}; their temp: {2}",
                    game, user.Item2, _gameTemp ?? "unknown");
            if (commandLine == null)
            {
                Log.InfoFormat("[{0}] Game command line not readable; home dir from Steam launch options: {1}",
                    game, GetHomeDir(game) ?? "none");
                return;
            }
            string dir = ParseHomeDir(commandLine);
            HomeDirs[game] = dir ?? "";
            Log.InfoFormat("[{0}] Home dir from the game command line: {1}", game, dir ?? "none");
        }

        static bool IsElevated(string game)
        {
            try
            {
                return Uac.IsProcessElevated();
            }
            catch (Exception ex)
            {
                Log.Warn($"[{game}] Could not read whether PC Telemetry runs elevated", ex);
                return false;
            }
        }

        static void ReadGameProcess(string game, bool readOwner, out string commandLine, out string sid)
        {
            commandLine = sid = null;
            string exe = game == "ats" ? "amtrucks.exe" : "eurotrucks2.exe";
            using (var searcher = new ManagementObjectSearcher(
                       $"SELECT Handle, CommandLine FROM Win32_Process WHERE Name = '{exe}'"))
            using (var processes = searcher.Get())
            {
                foreach (ManagementObject process in processes)
                {
                    using (process)
                    {
                        commandLine = process["CommandLine"] as string;
                        sid = readOwner ? OwnerSid(process, game) : null;
                        return;
                    }
                }
            }
        }

        public static string OwnerSid(ManagementObject process, string game)
        {
            try
            {
                using (var owner = process.InvokeMethod("GetOwnerSid", null, new InvokeMethodOptions(null, TimeSpan.FromSeconds(5))))
                    return Convert.ToUInt32(owner["ReturnValue"]) == 0 ? owner["Sid"] as string : null;
            }
            catch (Exception ex)
            {
                Log.Warn($"[{game}] Could not read the game's Windows user", ex);
                return null;
            }
        }

        static Tuple<string, string> FindGameUser(string game, string sid)
        {
            string own;
            using (var identity = WindowsIdentity.GetCurrent())
                own = identity.User?.Value;
            if (sid != null && sid == own)
                return null;
            string documents = sid == null ? null : DocumentsFor(sid, game);
            if (documents != null && Directory.Exists(Path.Combine(documents, GameProfileScanner.GameFolder(game))))
                return Tuple.Create(sid, documents);
            var candidates = new[] { Tuple.Create(own, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)) }
                .Concat(LocalUserSids().Where(s => s != own).Select(s => Tuple.Create(s, DocumentsFor(s, game))))
                .Where(c => c.Item2 != null)
                .ToList();
            var newest = NewestGameLog(candidates.Select(c => c.Item2), game);
            return candidates.FirstOrDefault(c => c.Item2 == newest && c.Item1 != own);
        }

        public static string NewestGameLog(IEnumerable<string> documents, string game) =>
            documents
                .Select(d => new { d, log = Path.Combine(d, GameProfileScanner.GameFolder(game), "game.log.txt") })
                .Where(x => File.Exists(x.log))
                .OrderByDescending(x => File.GetLastWriteTimeUtc(x.log))
                .Select(x => x.d)
                .FirstOrDefault();

        static IEnumerable<string> LocalUserSids()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(ProfileList))
                return key?.GetSubKeyNames().Where(s => s.StartsWith("S-1-5-21-") || s.StartsWith("S-1-12-1-")).ToList()
                       ?? new List<string>();
        }

        public static string DocumentsFor(string sid, string game)
        {
            try
            {
                string profile;
                using (var key = Registry.LocalMachine.OpenSubKey(ProfileList + "\\" + sid))
                    profile = key?.GetValue("ProfileImagePath") as string;
                string personal;
                using (var key = Registry.Users.OpenSubKey(sid + "\\" + ShellFolders + "User Shell Folders"))
                {
                    if (key == null)
                        return null;
                    personal = key.GetValue("Personal", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                }
                if (personal != null && profile != null)
                    personal = Regex.Replace(personal, "%USERPROFILE%", _ => profile, RegexOptions.IgnoreCase);
                if (string.IsNullOrEmpty(personal) || personal.Contains("%"))
                    using (var key = Registry.Users.OpenSubKey(sid + "\\" + ShellFolders + "Shell Folders"))
                        personal = key?.GetValue("Personal") as string;
                if (!string.IsNullOrEmpty(personal))
                    return personal;
                return string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, "Documents");
            }
            catch (Exception ex)
            {
                Log.WarnFormat("[{0}] Could not read the documents folder of Windows user {1}: {2}", game, sid, ex.Message);
                return null;
            }
        }

        public static string TempFor(string sid, string game)
        {
            try
            {
                string profile;
                using (var key = Registry.LocalMachine.OpenSubKey(ProfileList + "\\" + sid))
                    profile = key?.GetValue("ProfileImagePath") as string;
                if (string.IsNullOrEmpty(profile))
                    return null;
                string temp;
                using (var key = Registry.Users.OpenSubKey(sid + "\\Environment"))
                    temp = (key?.GetValue("TMP", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                            ?? key?.GetValue("TEMP", null, RegistryValueOptions.DoNotExpandEnvironmentNames)) as string;
                if (temp != null)
                    using (var key = Registry.Users.OpenSubKey(sid + "\\Volatile Environment"))
                        temp = Regex.Replace(temp, "%([^%]+)%", m =>
                            m.Groups[1].Value.Equals("USERPROFILE", StringComparison.OrdinalIgnoreCase)
                                ? profile
                                : key?.GetValue(m.Groups[1].Value) as string ?? Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? m.Value);
                return string.IsNullOrEmpty(temp) || temp.Contains("%") ? Path.Combine(profile, "AppData", "Local", "Temp") : temp;
            }
            catch (Exception ex)
            {
                Log.WarnFormat("[{0}] Could not read the temp folder of Windows user {1}: {2}", game, sid, ex.Message);
                return null;
            }
        }

        static RegistryKey OpenUserKey(string path)
        {
            string sid = _gameUser?.Item1;
            try
            {
                var key = sid == null ? null : Registry.Users.OpenSubKey(sid + "\\" + path);
                if (key != null)
                    return key;
            }
            catch (Exception ex)
            {
                Log.WarnFormat("Could not read {0} of Windows user {1}: {2}", path, sid, ex.Message);
            }
            return Registry.CurrentUser.OpenSubKey(path);
        }

        static string FromSteamLaunchOptions(string game)
        {
            try
            {
                string config = FindActiveLocalConfig();
                if (config == null)
                    return null;
                string appId = game == "ats" ? "270880" : "227300";
                var root = ParseVdf(File.ReadAllText(config));
                string options = Lookup(root, "UserLocalConfigStore", "Software", "Valve", "Steam", "apps", appId,
                    "LaunchOptions");
                string dir = options == null ? null : ParseHomeDir(options);
                Log.InfoFormat("[{0}] Home dir from Steam launch options ({1}): {2}", game, config, dir ?? "none");
                return dir;
            }
            catch (Exception ex)
            {
                Log.Warn($"[{game}] Could not read the Steam launch options", ex);
                return null;
            }
        }

        internal static string SteamRoot()
        {
            using (var key = OpenUserKey(@"Software\Valve\Steam"))
            {
                var path = key?.GetValue("SteamPath") as string;
                return string.IsNullOrEmpty(path) ? null : path.Replace('/', '\\');
            }
        }

        internal static int ActiveSteamUser()
        {
            using (var key = OpenUserKey(@"Software\Valve\Steam\ActiveProcess"))
                return key?.GetValue("ActiveUser") as int? ?? 0;
        }

        static string FindActiveLocalConfig()
        {
            string steamRoot = SteamRoot();
            int activeUser = ActiveSteamUser();
            if (string.IsNullOrEmpty(steamRoot))
                return null;
            string userData = Path.Combine(steamRoot, "userdata");
            if (!Directory.Exists(userData))
                return null;
            string active = Path.Combine(userData, activeUser.ToString(), "config", "localconfig.vdf");
            if (activeUser != 0 && File.Exists(active))
                return active;
            return Directory.GetDirectories(userData)
                .Select(d => Path.Combine(d, "config", "localconfig.vdf"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }

        internal static string ParseHomeDir(string commandLine)
        {
            var args = Tokenize(commandLine);
            int index = args.FindLastIndex(a => a.Equals("-homedir", StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index + 1 >= args.Count)
                return null;
            string dir = args[index + 1].TrimEnd('\\', '/');
            if (dir.Length == 0 || dir.StartsWith("-") || !Path.IsPathRooted(dir))
                return null;
            if (dir.EndsWith(":"))
                dir += "\\";
            return dir;
        }

        static List<string> Tokenize(string commandLine)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            bool quoted = false, any = false;
            foreach (char c in commandLine)
            {
                if (c == '"')
                {
                    quoted = !quoted;
                    any = true;
                }
                else if (char.IsWhiteSpace(c) && !quoted)
                {
                    if (any)
                        tokens.Add(current.ToString());
                    current.Clear();
                    any = false;
                }
                else
                {
                    current.Append(c);
                    any = true;
                }
            }
            if (any)
                tokens.Add(current.ToString());
            return tokens;
        }

        internal static string Lookup(Dictionary<string, object> node, params string[] path)
        {
            object value = node;
            foreach (string key in path)
            {
                var dict = value as Dictionary<string, object>;
                if (dict == null || !dict.TryGetValue(key, out value))
                    return null;
            }
            return value as string;
        }

        internal static Dictionary<string, object> ParseVdf(string text)
        {
            int pos = 0;
            return ParseVdfObject(text, ref pos);
        }

        static Dictionary<string, object> ParseVdfObject(string text, ref int pos)
        {
            var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                string key = ReadVdfToken(text, ref pos);
                if (key == null || key == "}")
                    return result;
                string next = ReadVdfToken(text, ref pos);
                if (next == null)
                    return result;
                result[key] = next == "{" ? ParseVdfObject(text, ref pos) : (object)next;
            }
        }

        static string ReadVdfToken(string text, ref int pos)
        {
            while (pos < text.Length)
            {
                if (char.IsWhiteSpace(text[pos]))
                    pos++;
                else if (text[pos] == '/' && pos + 1 < text.Length && text[pos + 1] == '/')
                    while (pos < text.Length && text[pos] != '\n')
                        pos++;
                else
                    break;
            }
            if (pos >= text.Length)
                return null;
            char c = text[pos];
            if (c == '{' || c == '}')
            {
                pos++;
                return c.ToString();
            }
            if (c != '"')
            {
                int start = pos;
                while (pos < text.Length && !char.IsWhiteSpace(text[pos]) && "{}\"".IndexOf(text[pos]) < 0)
                    pos++;
                return text.Substring(start, pos - start);
            }
            var token = new StringBuilder();
            pos++;
            while (pos < text.Length && text[pos] != '"')
            {
                if (text[pos] == '\\' && pos + 1 < text.Length && (text[pos + 1] == '\\' || text[pos + 1] == '"'))
                    pos++;
                token.Append(text[pos++]);
            }
            pos++;
            return token.ToString();
        }
    }
}
