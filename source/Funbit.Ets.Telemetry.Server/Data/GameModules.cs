using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public static class GameModules
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const int MaxNames = 16;
        static readonly TimeSpan AskLasts = TimeSpan.FromSeconds(10);
        static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(5);

        static readonly object Lock = new object();
        static readonly Dictionary<string, DateTime> Asks = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> Loaded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static DateTime _probedAt;

        public static void Asked(AppRequest request)
        {
            if (request.Modules == null)
                return;
            var now = DateTime.UtcNow;
            lock (Lock)
            {
                foreach (var stale in Asks.Where(a => now - a.Value >= AskLasts).Select(a => a.Key).ToList())
                    Asks.Remove(stale);
                foreach (var name in request.Modules)
                    if (Asks.ContainsKey(name) || Asks.Count < MaxNames)
                        Asks[name] = now;
            }
        }

        public static JObject For(AppRequest request)
        {
            if (request.Modules == null)
                return null;
            var result = new JObject();
            lock (Lock)
                foreach (var name in request.Modules)
                    if (Loaded.TryGetValue(name, out var version))
                        result[name] = version;
            return result;
        }

        public static void Reset()
        {
            lock (Lock)
            {
                Loaded.Clear();
                _probedAt = DateTime.MinValue;
            }
        }

        public static void Poll(string game, Process process)
        {
            HashSet<string> wanted;
            var now = DateTime.UtcNow;
            lock (Lock)
            {
                wanted = new HashSet<string>(Asks.Where(a => now - a.Value < AskLasts && !Loaded.ContainsKey(a.Key)).Select(a => a.Key),
                    StringComparer.OrdinalIgnoreCase);
                if (wanted.Count == 0 || now - _probedAt < ProbeEvery)
                    return;
                _probedAt = now;
            }
            var found = Probe(process, wanted);
            if (found.Count == 0)
                return;
            lock (Lock)
                foreach (var module in found)
                    Loaded[module.Key] = module.Value;
            foreach (var module in found)
                Log.InfoFormat("[{0}] Module {1} {2} loaded", game, module.Key, module.Value);
        }

        public static Dictionary<string, string> Probe(Process process, ICollection<string> names)
        {
            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ProcessModule module in process.Modules)
                    using (module)
                        if (names.Contains(module.ModuleName))
                            found[module.ModuleName] = module.FileVersionInfo.FileVersion ?? "";
            }
            catch (Exception)
            {
                // Unreadable while the process starts, and always when it runs elevated and this server does not.
            }
            return found;
        }
    }
}
