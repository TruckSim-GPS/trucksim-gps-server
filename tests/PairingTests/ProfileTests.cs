using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Security.Principal;
using Funbit.Ets.Telemetry.Server.Data;
using Newtonsoft.Json.Linq;

namespace PairingTests
{
    static partial class Program
    {
        const string SampleProfile = "SiiNunit\n{\nprofile_unit : _nameless.1 {\n colors: 2\n colors[0]: \"red|Red\"\n colors[1]: \"blue\"\n title: \"/x/y\"\n}\n\n}\n";

        static void ProfileFolders()
        {
            string temp = Path.Combine(Path.GetTempPath(), "tsgps-profiles-" + Guid.NewGuid().ToString("N"));
            var homeDirs = (ConcurrentDictionary<string, string>)typeof(GameHomeResolver).GetField("HomeDirs", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            homeDirs.TryGetValue("ets2", out var homeBefore);
            homeDirs["ets2"] = temp;
            try
            {
                string docs = Path.Combine(temp, "Euro Truck Simulator 2");
                string steam = Path.Combine(temp, "steam");
                string alpha = GameProfileScanner.EncodeHexName("Alpha"), beta = GameProfileScanner.EncodeHexName("Beta"), gamma = GameProfileScanner.EncodeHexName("Gamma");
                string Write(string dir, string file, string text)
                {
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, file);
                    File.WriteAllText(path, text);
                    return path;
                }
                string alphaSii = Write(Path.Combine(docs, "profiles", alpha), "profile.sii", SampleProfile);
                string alphaConfig = Write(Path.Combine(docs, "profiles", alpha), "config_local.cfg", "");
                Write(Path.Combine(docs, "profiles", beta), "config_local.cfg", "");
                Write(Path.Combine(docs, "profiles", "zz"), "profile.sii", SampleProfile);
                Write(Path.Combine(steam, gamma), "profile.sii", SampleProfile);
                Write(Path.Combine(docs, "steam_profiles", gamma), "config_local.cfg", "");

                var folders = GameProfileScanner.ScanProfiles("ets2", new[] { steam });
                var a = folders.Single(f => f.Id == alpha);
                var b = folders.Single(f => f.Id == beta);
                var g = folders.Single(f => f.Id == gamma);
                Check(folders.Count == 3 && a.Type == "local" && a.Name == "Alpha" && a.SiiPath == alphaSii && a.ConfigLocalPath == alphaConfig, "a local profile: its profile.sii and config_local.cfg");
                Check(b.SiiPath == null && b.ConfigLocalPath != null, "a profile folder with only config_local.cfg is listed");
                Check(g.Type == "steam" && g.SiiPath == Path.Combine(steam, gamma, "profile.sii") && g.ConfigLocalPath == Path.Combine(docs, "steam_profiles", gamma, "config_local.cfg"),
                    "a Steam Cloud profile: profile.sii under the Steam root, config_local.cfg under Documents");

                var paths = SavePath.ParseList("profile_unit.colors,title");
                var values = (JObject)GameProfileScanner.ReadValues(alphaSii, paths)["profile_unit.colors,title"];
                Check(values["colors"].ToObject<string[]>().SequenceEqual(new[] { "\"red|Red\"", "\"blue\"" }) && (string)values["title"] == "\"/x/y\"", "profile.sii values at the paths asked, raw");

                Directory.CreateDirectory(Path.Combine(docs, "mod", "two"));
                File.WriteAllBytes(Path.Combine(docs, "mod", "one.scs"), new byte[] { 1, 2, 3 });
                var files = GameProfileScanner.DescribeFiles("ets2", new[] { "one.scs", "one", "two.scs", "two", "..", "a\\b", "one.scs" }, new[] { "x1" });
                var mod = (JObject)files["mod"];
                Check(mod.Count == 2 && !(bool)mod["one.scs"]["dir"] && (long)mod["one.scs"]["size"] == 3 && ((string)mod["one.scs"]["fingerprint"]).Length == 64
                      && (bool)mod["two"]["dir"], "mod folder: a file with its size and fingerprint, a folder; missing and unsafe names left out");
                Check(((JObject)files["workshop"]).Count == 0, "workshop: only numeric item ids are looked up");

                var poll = typeof(ProfileWatcher).GetMethod("Poll", BindingFlags.NonPublic | BindingFlags.Static);
                var steamRoots = typeof(ProfileWatcher).GetField("_steamRoots", BindingFlags.NonPublic | BindingFlags.Static);
                var keys = typeof(ProfileWatcher).GetField("_keys", BindingFlags.NonPublic | BindingFlags.Static);
                var rootsBefore = steamRoots.GetValue(null);
                var keysBefore = keys.GetValue(null);
                steamRoots.SetValue(null, new System.Collections.Generic.List<string> { steam });
                keys.SetValue(null, null);
                try
                {
                    var states = (System.Collections.IDictionary)typeof(ProfileWatcher).GetField("States", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                    int Revision()
                    {
                        poll.Invoke(null, new object[] { "ets2" });
                        var state = states["ets2"];
                        return (int)state.GetType().GetField("Revision").GetValue(state);
                    }
                    int start = Revision();
                    Check(Revision() == start, "nothing written: the revision stays");
                    File.SetLastWriteTimeUtc(alphaConfig, DateTime.UtcNow.AddMinutes(1));
                    Check(Revision() == start + 1, "config_local.cfg written: one more");
                    ProfileWatcher.Asked(paths);
                    Check(Revision() == start + 1, "paths asked: profile.sii read, the revision stays");
                    File.SetLastWriteTimeUtc(alphaSii, DateTime.UtcNow.AddMinutes(2));
                    Check(Revision() == start + 1, "profile.sii written with the same values at those paths: the revision stays");
                    File.WriteAllText(alphaSii, SampleProfile.Replace("blue", "green"));
                    File.SetLastWriteTimeUtc(alphaSii, DateTime.UtcNow.AddMinutes(3));
                    Check(Revision() == start + 2, "a value at those paths changed: one more");
                    Check(ProfileWatcher.ProfileDir("ets2", "local", alpha) == Path.GetDirectoryName(alphaSii) && ProfileWatcher.ProfileDir("ets2", "local", beta) == null,
                        "the folder of a profile with a profile.sii");
                    Directory.Delete(Path.Combine(docs, "profiles", beta), true);
                    Check(Revision() == start + 3, "a profile gone: one more");
                }
                finally
                {
                    steamRoots.SetValue(null, rootsBefore);
                    keys.SetValue(null, keysBefore);
                }
            }
            finally
            {
                if (homeBefore != null)
                    homeDirs["ets2"] = homeBefore;
                else
                    homeDirs.TryRemove("ets2", out _);
                Directory.Delete(temp, true);
            }
        }

        static void GameUserDocuments()
        {
            string own = WindowsIdentity.GetCurrent().User.Value;
            string myDocuments = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            Check(string.Equals(GameHomeResolver.DocumentsFor(own, "ets2"), myDocuments, StringComparison.OrdinalIgnoreCase),
                "this user's documents from the registry match Windows' own answer");
            string system = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "system32", "config", "systemprofile", "Documents");
            Check(string.Equals(GameHomeResolver.DocumentsFor("S-1-5-18", "ets2"), system, StringComparison.OrdinalIgnoreCase),
                "another user's documents expand that user's profile folder, not ours");
            Check(GameHomeResolver.DocumentsFor("S-1-5-21-1-2-3-4242", "ets2") == null, "a user who is not signed in has no documents");
            string probe = Path.GetTempFileName();
            try
            {
                Check(File.Exists(Path.Combine(GameHomeResolver.TempFor(own, "ets2"), Path.GetFileName(probe))),
                    "this user's temp from the registry is Windows' own temp folder");
            }
            finally
            {
                File.Delete(probe);
            }
            Check(string.Equals(GameHomeResolver.TempFor("S-1-5-18", "ets2"), Path.Combine(Path.GetDirectoryName(system), "AppData", "Local", "Temp"), StringComparison.OrdinalIgnoreCase),
                "another user's temp expands that user's profile folder, not ours");
            Check(GameHomeResolver.TempFor("S-1-5-21-1-2-3-4242", "ets2") == null, "a user who is not signed in has no temp");

            using (var searcher = new ManagementObjectSearcher($"SELECT Handle FROM Win32_Process WHERE ProcessId = {System.Diagnostics.Process.GetCurrentProcess().Id}"))
            using (var processes = searcher.Get())
                foreach (ManagementObject process in processes)
                    using (process)
                        Check(GameHomeResolver.OwnerSid(process, "ets2") == own, "a process's Windows user");

            string temp = Path.Combine(Path.GetTempPath(), "tsgps-users-" + Guid.NewGuid().ToString("N"));
            string older = Path.Combine(temp, "older"), newer = Path.Combine(temp, "newer"), empty = Path.Combine(temp, "empty");
            var homeDirs = (ConcurrentDictionary<string, string>)typeof(GameHomeResolver).GetField("HomeDirs", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var gameUser = typeof(GameHomeResolver).GetField("_gameUser", BindingFlags.NonPublic | BindingFlags.Static);
            homeDirs.TryGetValue("ets2", out var homeBefore);
            var userBefore = gameUser.GetValue(null);
            try
            {
                foreach (var dir in new[] { older, newer })
                {
                    Directory.CreateDirectory(Path.Combine(dir, "Euro Truck Simulator 2"));
                    File.WriteAllText(Path.Combine(dir, "Euro Truck Simulator 2", "game.log.txt"), "");
                }
                Directory.CreateDirectory(Path.Combine(empty, "Euro Truck Simulator 2"));
                File.SetLastWriteTimeUtc(Path.Combine(older, "Euro Truck Simulator 2", "game.log.txt"), DateTime.UtcNow.AddHours(-1));
                Check(GameHomeResolver.NewestGameLog(new[] { empty, older, newer }, "ets2") == newer, "the documents whose game log was written last");
                Check(GameHomeResolver.NewestGameLog(new[] { empty }, "ets2") == null, "no game log: none");

                homeDirs["ets2"] = "";
                gameUser.SetValue(null, Tuple.Create("S-1-5-21-1-2-3-4242", newer));
                Check(GameProfileScanner.GetDocumentsRoot("ets2") == Path.Combine(newer, "Euro Truck Simulator 2"), "the game's user's documents replace ours");
                homeDirs["ets2"] = older;
                Check(GameProfileScanner.GetDocumentsRoot("ets2") == Path.Combine(older, "Euro Truck Simulator 2"), "-homedir still wins");
                gameUser.SetValue(null, null);
                homeDirs["ets2"] = "";
                Check(GameProfileScanner.GetDocumentsRoot("ets2") == Path.Combine(myDocuments, "Euro Truck Simulator 2"), "no other user: our documents");
            }
            finally
            {
                gameUser.SetValue(null, userBefore);
                if (homeBefore == null)
                    homeDirs.TryRemove("ets2", out _);
                else
                    homeDirs["ets2"] = homeBefore;
                Directory.Delete(temp, true);
            }
        }
    }
}
