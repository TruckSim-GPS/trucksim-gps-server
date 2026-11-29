using System;
using System.Collections.Generic;
using Funbit.Ets.Telemetry.Server.Data;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json;

namespace Funbit.Ets.Telemetry.Server.Controllers
{
    /// <summary>
    /// Endpoint helpers for the game profile API. The state endpoint is cheap enough to poll:
    /// it only reads in-memory state maintained by <see cref="ProfileWatcher"/>
    /// and the cached <see cref="SteamPersona"/> name.
    /// </summary>
    public static class GameProfileEndpoints
    {
        public class FilesRequest
        {
            public List<string> Mod { get; set; }
            public List<string> Workshop { get; set; }
        }

        public static bool IsValidGame(string game)
        {
            return game == "ets2" || game == "ats";
        }

        static bool IsRunning(string game)
        {
            return Ets2ProcessHelper.IsEts2Running &&
                string.Equals(Ets2ProcessHelper.LastRunningGameName, game, StringComparison.OrdinalIgnoreCase);
        }

        public static string GetStateJson(string game, List<SavePath> keys)
        {
            ProfileWatcher.Asked(keys);
            return JsonConvert.SerializeObject(new
            {
                gameRunning = IsRunning(game),
                game,
                revision = ProfileWatcher.GetRevision(game),
                steamName = SteamPersona.GetName(),
            }, JsonHelper.RestSettings);
        }

        public static string GetProfilesJson(string game)
        {
            var profiles = GameProfileScanner.GetProfiles(game);
            return JsonConvert.SerializeObject(new { game, profiles }, JsonHelper.RestSettings);
        }

        public static string GetProfileJson(string game, string id, string type, List<SavePath> keys)
        {
            return JsonConvert.SerializeObject(GameProfileScanner.ReadProfile(game, id, type, keys), JsonHelper.RestSettings);
        }

        public static string GetFilesJson(string game, FilesRequest request)
        {
            var files = GameProfileScanner.DescribeFiles(game, request?.Mod ?? new List<string>(), request?.Workshop ?? new List<string>());
            return JsonConvert.SerializeObject(files, JsonHelper.RestSettings);
        }
    }
}
