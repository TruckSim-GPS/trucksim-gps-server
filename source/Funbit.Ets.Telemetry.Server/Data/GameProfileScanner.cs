using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;
using SIIDecryptSharp;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public class ProfileFolder
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Type { get; set; }
        public string SiiPath { get; set; }
        public string ConfigLocalPath { get; set; }
    }

    public class ProfileListing
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Type { get; set; }
        public long? ProfileSiiWritten { get; set; }
        public long? ConfigLocalCfgWritten { get; set; }
    }

    public class ProfileValues
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Type { get; set; }
        public JObject Values { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Reads ETS2/ATS profiles from disk: local profiles under the game's Documents folder, Steam Cloud profiles under
    /// Steam userdata with their config_local.cfg under Documents. Profile folder names are the hex-encoded profile name.
    /// </summary>
    public static class GameProfileScanner
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const string ProfileSii = "profile.sii";
        const string ConfigLocal = "config_local.cfg";
        const int MaxFiles = 4096;

        static readonly ConcurrentDictionary<string, Tuple<long, DateTime, string>> FingerprintCache =
            new ConcurrentDictionary<string, Tuple<long, DateTime, string>>();

        public static string GetDocumentsRoot(string game)
        {
            string documents = GameHomeResolver.GetHomeDir(game) ??
                               Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string folder = game == "ats" ? "American Truck Simulator" : "Euro Truck Simulator 2";
            return Path.Combine(documents, folder);
        }

        static string GetSteamAppId(string game)
        {
            return game == "ats" ? "270880" : "227300";
        }

        static string GetSteamRoot()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
            {
                var path = key?.GetValue("SteamPath") as string;
                return string.IsNullOrEmpty(path) ? null : path.Replace('/', '\\');
            }
        }

        public static IEnumerable<string> GetSteamProfileRoots(string game)
        {
            string steamRoot = GetSteamRoot();
            if (steamRoot == null)
                yield break;
            string userData = Path.Combine(steamRoot, "userdata");
            if (!Directory.Exists(userData))
                yield break;
            foreach (var account in Directory.GetDirectories(userData))
            {
                string profiles = Path.Combine(account, GetSteamAppId(game), "remote", "profiles");
                if (Directory.Exists(profiles))
                    yield return profiles;
            }
        }

        public static List<ProfileFolder> ScanProfiles(string game, IReadOnlyCollection<string> steamRoots)
        {
            var result = new List<ProfileFolder>();
            string documents = GetDocumentsRoot(game);
            foreach (var dir in Subfolders(Path.Combine(documents, "profiles")))
                Add(result, "local", Path.GetFileName(dir), Existing(dir, ProfileSii), Existing(dir, ConfigLocal));

            var steamIds = Subfolders(Path.Combine(documents, "steam_profiles"))
                .Concat(steamRoots.SelectMany(Subfolders))
                .Select(Path.GetFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var id in steamIds)
                Add(result, "steam", id,
                    steamRoots.Select(root => Existing(Path.Combine(root, id), ProfileSii)).FirstOrDefault(p => p != null),
                    Existing(Path.Combine(documents, "steam_profiles", id), ConfigLocal));
            return result;
        }

        static void Add(List<ProfileFolder> result, string type, string id, string sii, string configLocal)
        {
            string name = TryDecodeHexName(id);
            if (name == null || (sii == null && configLocal == null))
                return;
            result.Add(new ProfileFolder { Id = id, Name = name, Type = type, SiiPath = sii, ConfigLocalPath = configLocal });
        }

        static IEnumerable<string> Subfolders(string root) =>
            Directory.Exists(root) ? Directory.GetDirectories(root) : Enumerable.Empty<string>();

        static string Existing(string dir, string file)
        {
            string path = Path.Combine(dir, file);
            return File.Exists(path) ? path : null;
        }

        public static long? WrittenAt(string path) =>
            path != null && File.Exists(path) ? SaveWatcher.ToUnixMs(File.GetLastWriteTimeUtc(path)) : (long?)null;

        public static List<ProfileListing> GetProfiles(string game)
        {
            var roots = GetSteamProfileRoots(game).ToList();
            var profiles = ScanProfiles(game, roots).Select(p => new ProfileListing
            {
                Id = p.Id,
                Name = p.Name,
                Type = p.Type,
                ProfileSiiWritten = WrittenAt(p.SiiPath),
                ConfigLocalCfgWritten = WrittenAt(p.ConfigLocalPath)
            }).ToList();
            Log.InfoFormat("[{0}] Profiles found: {1} local, {2} steam (documents: {3}; steam: {4})",
                game, profiles.Count(p => p.Type == "local"), profiles.Count(p => p.Type == "steam"), GetDocumentsRoot(game),
                GetSteamRoot() ?? "not found");
            return profiles;
        }

        public static string ResolveProfileSiiPath(string game, string id, string type)
        {
            if (type == "local")
                return Existing(Path.Combine(GetDocumentsRoot(game), "profiles", id), ProfileSii);
            return GetSteamProfileRoots(game).Select(root => Existing(Path.Combine(root, id), ProfileSii)).FirstOrDefault(p => p != null);
        }

        public static ProfileValues ReadProfile(string game, string id, string type, IReadOnlyCollection<SavePath> paths)
        {
            var result = new ProfileValues { Id = id, Name = TryDecodeHexName(id) ?? id, Type = type };
            string path = ResolveProfileSiiPath(game, id, type);
            if (path == null)
            {
                Log.WarnFormat("[{0}] profile.sii not found for {1} profile '{2}' (id {3})", game, type, result.Name, id);
                result.Error = "profile_sii_missing";
                return result;
            }
            try
            {
                result.Values = ReadValues(path, paths);
            }
            catch (Exception ex)
            {
                Log.Warn($"[{game}] Could not read '{path}'", ex);
                result.Error = "read_failed";
            }
            return result;
        }

        public static JObject ReadValues(string siiPath, IReadOnlyCollection<SavePath> paths)
        {
            using (var reader = new StreamReader(new MemoryStream(Decryptor.Decrypt(siiPath)), Encoding.UTF8))
                return SaveReader.Read(reader, paths);
        }

        /// <summary>What exists among the entries the app names in the game's mod folder and among its Steam Workshop items.</summary>
        public static JObject DescribeFiles(string game, IEnumerable<string> modEntries, IEnumerable<string> workshopItems)
        {
            string modRoot = Path.Combine(GetDocumentsRoot(game), "mod");
            var mods = new JObject();
            int asked = 0;
            foreach (var name in modEntries.Where(IsPlainName).Distinct().Take(MaxFiles))
            {
                asked++;
                string path = Path.Combine(modRoot, name);
                if (Directory.Exists(path))
                {
                    mods[name] = new JObject { ["dir"] = true };
                    continue;
                }
                if (!File.Exists(path))
                    continue;
                var file = new JObject { ["dir"] = false };
                try
                {
                    file["fingerprint"] = GetFingerprint(path, out long size);
                    file["size"] = size;
                }
                catch (Exception ex)
                {
                    Log.Warn($"[{game}] Could not fingerprint '{path}'", ex);
                }
                mods[name] = file;
            }

            var items = new JObject();
            var ids = workshopItems.Where(i => ulong.TryParse(i, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)).Distinct().Take(MaxFiles).ToList();
            if (ids.Count > 0)
            {
                string steamRoot = GetSteamRoot();
                var contentRoots = steamRoot == null
                    ? new List<string>()
                    : GetSteamLibraryPaths(steamRoot).Select(l => Path.Combine(l, "steamapps", "workshop", "content", GetSteamAppId(game))).ToList();
                foreach (var id in ids)
                    if (contentRoots.Any(root => Directory.Exists(Path.Combine(root, id))))
                        items[id] = new JObject { ["dir"] = true };
            }

            Log.InfoFormat("[{0}] Mod folder: {1} of {2} entries found; workshop: {3} of {4} items found",
                game, mods.Count, asked, items.Count, ids.Count);
            foreach (var entry in mods.Properties())
                Log.InfoFormat("  {0,-48} {1,10} {2}", entry.Name,
                    entry.Value["size"] != null ? $"{(long)entry.Value["size"] / 1048576.0:F1} MB" : (bool)entry.Value["dir"] ? "folder" : "-",
                    entry.Value["fingerprint"] != null ? ((string)entry.Value["fingerprint"]).Substring(0, 8) : "-");
            return new JObject { ["mod"] = mods, ["workshop"] = items };
        }

        static bool IsPlainName(string name) =>
            !string.IsNullOrEmpty(name) && name.Length <= 255 && name != "." && name != ".." &&
            name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

        static IEnumerable<string> GetSteamLibraryPaths(string steamRoot)
        {
            yield return steamRoot;
            string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdfPath))
                yield break;
            string vdf;
            try
            {
                vdf = File.ReadAllText(vdfPath);
            }
            catch (IOException ex)
            {
                Log.WarnFormat("Could not read Steam library list '{0}': {1}", vdfPath, ex.Message);
                yield break;
            }
            foreach (Match match in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\""))
                yield return match.Groups[1].Value.Replace(@"\\", @"\");
        }

        /// <summary>
        /// Content-derived file identity that survives renames: a SHA-256 over the first and last mebibyte plus the
        /// file length. The size comes from the opened stream so a symlink reports its target's size.
        /// </summary>
        public static string GetFingerprint(string filePath, out long fileSize)
        {
            DateTime lastWrite = File.GetLastWriteTimeUtc(filePath);
            Tuple<long, DateTime, string> cached;
            if (FingerprintCache.TryGetValue(filePath, out cached) && cached.Item2 == lastWrite)
            {
                fileSize = cached.Item1;
                return cached.Item3;
            }

            const int sampleSize = 1024 * 1024;
            using (var sha = SHA256.Create())
            using (var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fileSize = stream.Length;

                int headSize = (int)Math.Min(sampleSize, fileSize);
                var buffer = new byte[headSize];
                ReadFully(stream, buffer);
                sha.TransformBlock(buffer, 0, headSize, null, 0);

                int tailSize = (int)Math.Min(sampleSize, fileSize);
                stream.Seek(-tailSize, SeekOrigin.End);
                buffer = new byte[tailSize];
                ReadFully(stream, buffer);
                sha.TransformBlock(buffer, 0, tailSize, null, 0);

                var lengthBytes = BitConverter.GetBytes(fileSize);
                sha.TransformFinalBlock(lengthBytes, 0, lengthBytes.Length);

                string fingerprint = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                FingerprintCache[filePath] = Tuple.Create(fileSize, lastWrite, fingerprint);
                return fingerprint;
            }
        }

        static void ReadFully(Stream stream, byte[] buffer)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer, total, buffer.Length - total);
                if (read <= 0)
                    throw new EndOfStreamException();
                total += read;
            }
        }

        /// <summary>
        /// Decodes a profile folder name, or returns null when it is not strictly a pair of
        /// hex digits per byte. Callers rely on this to reject ids that could act as a path.
        /// </summary>
        public static string TryDecodeHexName(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0)
                return null;
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                int high = HexDigit(hex[i * 2]);
                int low = HexDigit(hex[i * 2 + 1]);
                if (high < 0 || low < 0)
                    return null;
                bytes[i] = (byte)((high << 4) | low);
            }
            return Encoding.UTF8.GetString(bytes);
        }

        static int HexDigit(char c)
        {
            if (c >= '0' && c <= '9')
                return c - '0';
            if (c >= 'a' && c <= 'f')
                return c - 'a' + 10;
            if (c >= 'A' && c <= 'F')
                return c - 'A' + 10;
            return -1;
        }

        public static string EncodeHexName(string name)
        {
            return BitConverter.ToString(Encoding.UTF8.GetBytes(name)).Replace("-", "");
        }
    }
}
