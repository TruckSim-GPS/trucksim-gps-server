using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json;

namespace Funbit.Ets.Telemetry.Server.Data
{
    /// <summary>
    /// Watches the running game's profile folders and counts a revision up whenever a profile appears or goes, a
    /// profile's config_local.cfg is written, or the profile.sii values at the paths the app asks for change.
    /// </summary>
    public static class ProfileWatcher
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const int PollIntervalMs = 1000;

        class Profile
        {
            public string Name;
            public string SiiPath;
            public long? ConfigLocalWritten;
            public long? SiiWritten;
            public string ValuesKey;
            public string Values;
        }

        class State
        {
            public int Revision;
            public Dictionary<string, Profile> Profiles = new Dictionary<string, Profile>();
        }

        static readonly Regex ConfigLineRegex = new Regex(
            @"^\s*uset\s+(\S+)\s+""([^""]*)""", RegexOptions.Compiled);

        static readonly object Lock = new object();
        static readonly Dictionary<string, State> States = new Dictionary<string, State>
        {
            { "ets2", new State() },
            { "ats", new State() },
        };
        static List<SavePath> _keys;
        static string _configPath;
        static DateTime _configWrittenAt;
        static Dictionary<string, string> _config = new Dictionary<string, string>();
        static List<string> _steamRoots = new List<string>();
        static string _lastError;
        static Thread _thread;

        public static int GetRevision(string game)
        {
            Start();
            lock (Lock)
                return States[game].Revision;
        }

        public static void Asked(List<SavePath> keys)
        {
            if (keys == null || keys.Count == 0)
                return;
            lock (Lock)
                _keys = keys;
        }

        /// <summary>The folder holding a watched profile's profile.sii, its save folder and config.cfg; null when unknown.</summary>
        public static string ProfileDir(string game, string type, string id)
        {
            lock (Lock)
                return States[game].Profiles.TryGetValue(type + "/" + id, out var profile) && profile.SiiPath != null
                    ? Path.GetDirectoryName(profile.SiiPath)
                    : null;
        }

        public static IReadOnlyDictionary<string, string> ReadConfig(string path)
        {
            var writtenAt = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            lock (Lock)
                if (path == _configPath && writtenAt == _configWrittenAt)
                    return _config;
            var config = new Dictionary<string, string>();
            if (writtenAt != DateTime.MinValue)
                using (var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                    config = ParseConfig(reader);
            lock (Lock)
            {
                _configPath = path;
                _configWrittenAt = writtenAt;
                _config = config;
            }
            return config;
        }

        public static void Start()
        {
            lock (Lock)
            {
                if (_thread != null)
                    return;
                Log.Info("Profile watcher started");
                _thread = new Thread(PollLoop) { IsBackground = true, Name = "ProfileWatcher" };
                _thread.Start();
            }
        }

        static void PollLoop()
        {
            string watched = null;
            while (true)
            {
                try
                {
                    string game = RunningGame();
                    if (game != watched)
                    {
                        if (watched != null)
                        {
                            GameLogReader.Poll(watched);
                            Log.InfoFormat("[{0}] Game closed; stopped watching", watched);
                        }
                        if (game != null)
                        {
                            GameHomeResolver.ResolveFromRunningGame(game);
                            _steamRoots = GameProfileScanner.GetSteamProfileRoots(game).ToList();
                            Log.InfoFormat("[{0}] Game detected (exe v{1}); documents root: {2}", game,
                                Ets2ProcessHelper.LastRunningGameProductVersion ?? "unknown",
                                GameProfileScanner.GetDocumentsRoot(game));
                        }
                        watched = game;
                    }
                    if (watched != null)
                        Poll(watched);
                    _lastError = null;
                }
                catch (Exception ex)
                {
                    // Transient sharing violations are expected while the game writes;
                    // nothing here may ever take down the server process.
                    string error = ex.GetType().Name + ": " + ex.Message;
                    if (error != _lastError)
                        Log.WarnFormat("[{0}] Profile scan failed: {1}; retrying silently", watched, error);
                    _lastError = error;
                }
                Thread.Sleep(PollIntervalMs);
            }
        }

        static string RunningGame()
        {
            if (!Ets2ProcessHelper.IsEts2Running)
                return null;
            return string.Equals(Ets2ProcessHelper.LastRunningGameName, "ATS",
                StringComparison.OrdinalIgnoreCase) ? "ats" : "ets2";
        }

        static void Poll(string game)
        {
            var found = GameProfileScanner.ScanProfiles(game, _steamRoots);
            Dictionary<string, Profile> known;
            List<SavePath> keys;
            lock (Lock)
            {
                known = States[game].Profiles;
                keys = _keys;
            }
            GameLogReader.Poll(game);

            // A root that is briefly unreadable must not read as every profile deleted.
            if (found.Count == 0 && known.Count > 0)
                return;

            string keysKey = keys == null ? null : string.Join(";", keys.Select(k => k.Text));
            var profiles = new Dictionary<string, Profile>();
            var changes = new List<string>();
            foreach (var folder in found)
            {
                string key = folder.Type + "/" + folder.Id;
                var profile = new Profile
                {
                    Name = folder.Name,
                    SiiPath = folder.SiiPath,
                    ConfigLocalWritten = GameProfileScanner.WrittenAt(folder.ConfigLocalPath),
                    SiiWritten = GameProfileScanner.WrittenAt(folder.SiiPath)
                };
                profiles[key] = profile;
                if (!known.TryGetValue(key, out var old))
                {
                    Read(profile, keys, keysKey);
                    if (known.Count > 0)
                        changes.Add(string.Format("Profile '{0}' ({1}) added", folder.Name, folder.Type));
                    continue;
                }
                profile.ValuesKey = old.ValuesKey;
                profile.Values = old.Values;
                if (profile.ConfigLocalWritten != old.ConfigLocalWritten)
                    changes.Add(string.Format("Profile '{0}' ({1}) config_local.cfg written", folder.Name, folder.Type));
                bool siiWritten = profile.SiiWritten != old.SiiWritten;
                if (!siiWritten && profile.ValuesKey == keysKey)
                    continue;
                if (!Read(profile, keys, keysKey))
                {
                    profile.SiiWritten = old.SiiWritten;
                    profile.ValuesKey = old.ValuesKey;
                    profile.Values = old.Values;
                    continue;
                }
                if (siiWritten && (keysKey == null || old.ValuesKey != keysKey || profile.Values != old.Values))
                    changes.Add(string.Format("Profile '{0}' ({1}) profile.sii changed", folder.Name, folder.Type));
            }
            foreach (var pair in known.Where(k => !profiles.ContainsKey(k.Key)))
                changes.Add(string.Format("Profile '{0}' removed", pair.Value.Name));
            if (known.Count == 0 && found.Count > 0)
                changes.Add(string.Format("Profiles found: {0}", found.Count));

            int revision;
            lock (Lock)
            {
                var state = States[game];
                state.Profiles = profiles;
                if (changes.Count > 0)
                    state.Revision++;
                revision = state.Revision;
            }
            foreach (var change in changes)
                Log.InfoFormat("[{0}] {1}, revision {2}", game, change, revision);
        }

        static bool Read(Profile profile, List<SavePath> keys, string keysKey)
        {
            profile.ValuesKey = keysKey;
            profile.Values = null;
            if (keys == null || profile.SiiPath == null)
                return true;
            try
            {
                profile.Values = GameProfileScanner.ReadValues(profile.SiiPath, keys).ToString(Formatting.None);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not read '{profile.SiiPath}'", ex);
                profile.ValuesKey = null;
                return false;
            }
        }

        public static Dictionary<string, string> ParseConfig(TextReader reader)
        {
            var config = new Dictionary<string, string>();
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                var match = ConfigLineRegex.Match(line);
                if (match.Success)
                    config[match.Groups[1].Value] = match.Groups[2].Value;
            }
            return config;
        }
    }
}
