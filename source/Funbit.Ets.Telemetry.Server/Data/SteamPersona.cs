using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Funbit.Ets.Telemetry.Server.Data
{
    /// <summary>
    /// Persona name of the signed-in Steam user, from Steam's config/loginusers.vdf. Without a
    /// signed-in user, the only account marked MostRecent. Null when none is found.
    /// </summary>
    public static class SteamPersona
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const ulong SteamId64Base = 76561197960265728UL;

        static readonly object Lock = new object();
        static Tuple<string, DateTime, int, string> _cached;
        static string _lastError;

        public static string GetName()
        {
            try
            {
                string steamRoot = GameHomeResolver.SteamRoot();
                if (string.IsNullOrEmpty(steamRoot))
                    return null;
                string path = Path.Combine(steamRoot, "config", "loginusers.vdf");
                if (!File.Exists(path))
                    return null;
                DateTime lastWrite = File.GetLastWriteTimeUtc(path);
                int activeUser = GameHomeResolver.ActiveSteamUser();
                lock (Lock)
                {
                    if (_cached == null || _cached.Item1 != path || _cached.Item2 != lastWrite || _cached.Item3 != activeUser)
                        _cached = Tuple.Create(path, lastWrite, activeUser, PickPersonaName(File.ReadAllText(path), activeUser));
                    return _cached.Item4;
                }
            }
            catch (Exception ex)
            {
                if (ex.Message != _lastError)
                    Log.WarnFormat("Could not read the Steam persona name: {0}", ex.Message);
                _lastError = ex.Message;
                return null;
            }
        }

        public static string PickPersonaName(string loginUsersVdf, int activeAccountId)
        {
            object node;
            var users = GameHomeResolver.ParseVdf(loginUsersVdf).TryGetValue("users", out node)
                ? node as Dictionary<string, object>
                : null;
            if (users == null)
                return null;
            Dictionary<string, object> user;
            if (activeAccountId != 0)
                user = users.TryGetValue((SteamId64Base + (uint)activeAccountId).ToString(), out node)
                    ? node as Dictionary<string, object>
                    : null;
            else
            {
                var recent = users.Values.OfType<Dictionary<string, object>>()
                    .Where(u => GameHomeResolver.Lookup(u, "MostRecent") == "1")
                    .ToList();
                user = recent.Count == 1 ? recent[0] : null;
            }
            string name = user == null ? null : GameHomeResolver.Lookup(user, "PersonaName");
            return string.IsNullOrEmpty(name) ? null : name;
        }
    }
}
