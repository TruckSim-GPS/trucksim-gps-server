using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Funbit.Ets.Telemetry.Server.Data;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PairingTests
{
    static partial class Program
    {
        static string FileEntry(string name, string template, params string[] patterns) =>
            string.Join("|", new[] { name, template }.Concat(patterns).Select(Uri.EscapeDataString));

        static AppRequest FilesRequest(string files, string seen = null)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["X-TSGPS-Files"] = files, ["X-TSGPS-Files-Seen"] = seen };
            return AppRequest.From("d1", name => headers.TryGetValue(name, out var v) ? v : null);
        }

        static void FileLinesHeaders()
        {
            Check(AppRequest.From("d1", name => null).Files == null && FilesRequest("").Files == null, "no header: nothing asked");

            var asked = FilesRequest(FileEntry("a-1", "{temp}/x/{gamePid}.log", @"^\[x\] (.+)$", "a|b,c") + " , " + FileEntry("b", @"{gameDocuments}\y\z.log", "q"),
                "a-1:7:12, b:x:1, c:1:2, bad");
            var a = asked.Files[0];
            var b = asked.Files[1];
            Check(asked.Files.Count == 2 && a.Name == "a-1" && a.Template == "{temp}/x/{gamePid}.log" && a.Patterns.SequenceEqual(new[] { @"^\[x\] (.+)$", "a|b,c" })
                  && b.Name == "b" && b.Template == @"{gameDocuments}\y\z.log" && b.Patterns.SequenceEqual(new[] { "q" }), "name, template and patterns, each unescaped on its own");
            Check(a.Session == 7 && a.Next == 12 && b.Session == 0 && b.Next == 0, "each name's cursor; a malformed one is ignored");

            string Valid(string name) => FileEntry(name, "{temp}/f.log", "p");
            var five = FilesRequest(string.Join(",", Enumerable.Range(1, 5).Select(i => Valid("f" + i))));
            Check(five.Files.Select(f => f.Name).SequenceEqual(new[] { "f1", "f2", "f3", "f4" }), "at most 4 files");
            Check(FilesRequest(Valid("f1") + "," + FileEntry("f1", "{temp}/g.log", "p")).Files.Single().Template == "{temp}/f.log", "a repeated name: the first one");

            foreach (var name in new[] { "", "A", "a_b", "a.b", "a b", "a\n", new string('a', 33) })
                Check(FilesRequest(Valid(name) + "," + Valid("ok")).Files.Single().Name == "ok", "a bad name drops its entry only: " + Uri.EscapeDataString(name));
            Check(FilesRequest(Valid(new string('a', 32))).Files != null, "a 32-character name");

            string longTemplate = "{temp}/" + new string('x', 189) + ".log";
            Check(longTemplate.Length == 200 && FilesRequest(FileEntry("t", longTemplate, "p")).Files != null
                  && FilesRequest(FileEntry("t", "{temp}/" + new string('x', 190) + ".log", "p")).Files == null, "a template up to 200 characters");
            Check(FilesRequest(FileEntry("t", "{temp}/f.log")).Files == null, "no pattern: dropped");
            Check(FilesRequest(FileEntry("t", "{temp}/f.log", Enumerable.Range(0, 8).Select(i => "p" + i).ToArray())).Files.Single().Patterns.Count == 8
                  && FilesRequest(FileEntry("t", "{temp}/f.log", Enumerable.Range(0, 9).Select(i => "p" + i).ToArray())).Files == null, "1 to 8 patterns");
            Check(FilesRequest(FileEntry("t", "{temp}/f.log", new string('p', 256))).Files != null
                  && FilesRequest(FileEntry("t", "{temp}/f.log", "p", new string('p', 257))).Files == null, "a pattern up to 256 characters");
            Check(FilesRequest(FileEntry("t", "{temp}/f.log", "p", "")).Files == null, "an empty pattern: dropped");
            Check(FilesRequest(FileEntry("t", "C:/f.log", "p") + "," + Valid("ok")).Files.Single().Name == "ok", "a bad template drops its entry only");
        }

        static void FileTemplates()
        {
            foreach (var template in new[] { "{temp}/f.log", @"{temp}\a b\c_d-1.2.log", "{gameDocuments}/{gamePid}/x{gamePid}.LOG", "{temp}/.f.log", "{temp}/f*.log", "{temp}/a*/f*-{gamePid}*.log" })
                Check(FileLines.IsTemplate(template), "accepted: " + template);
            var refused = new[]
            {
                "{temp}/../f.log", "{temp}/a/..", "{temp}/a/../b.log", "{temp}/a..b.log",
                @"C:\f.log", "C:/f.log", "/f.log", @"\\host\share\f.log", "f.log", "",
                "{home}/f.log", "{TEMP}/f.log", "{temp}/{user}/f.log", "{temp}/{gamePid", "{temp}/{gamepid}.log", "{temp}{temp}/f.log", " {temp}/f.log",
                "{temp}/a:b.log", "{temp}/f.log:stream", "{temp}/*.log", "{temp}/*/f.log", "{temp}/f*", "{temp}/a*/../f.log", "{temp}/f?.log", "{temp}/%TEMP%/f.log", "{temp}/~f.log", "{temp}/$f.log",
                "{temp}/f\u00e9.log", "{temp}/f.log\n", "{temp}/f\".log", "{temp}/f<.log",
                "{temp}//f.log", "{temp}/f/", @"{temp}\", "{temp}", "{temp}f.log",
                "{localAppData}/f.log", "{temp}/f.txt", "{temp}/Settings.json", "{temp}/f.log.txt", "{temp}/f"
            };
            foreach (var template in refused)
                Check(!FileLines.IsTemplate(template), "refused: " + Uri.EscapeDataString(template));

            string temp = Path.GetFullPath(Path.GetTempPath());
            Check(FileLines.Resolve("{temp}/a/{gamePid}.log", "ets2", 4242) == Path.Combine(temp, "a", "4242.log"), "{gamePid} is the game's process id, under the temp folder");
            Check(FileLines.Resolve(@"{localAppData}\a\b.log", "ets2", 1) == null, "local app data is no root");
            Check(FileLines.Resolve("{temp}/a.txt", "ets2", 1) == null, "only log files");
            Check(FileLines.Resolve("{gameDocuments}/b.log", "ats", 1) == Path.GetFullPath(Path.Combine(GameProfileScanner.GetDocumentsRoot("ats"), "b.log")),
                "under the game's documents folder");
            Check(FileLines.Resolve("{temp}/a.log", "ets2", 0) == null, "no game running: nothing");
            foreach (var escape in new[] { "{temp}/../f.log", "{temp}/a/../../f.log", "{gameDocuments}/../f.log", "{temp}/..", "{temp}/nul", "{temp}/a/nul" })
                Check(FileLines.Resolve(escape, "ets2", 1) == null, "a path that leaves its root: nothing: " + escape);

            string folderName = "tsgps-files-" + Guid.NewGuid().ToString("N");
            string folder = Path.Combine(temp, folderName);
            string newest = "{temp}/" + folderName + "/f-{gamePid}-*.log";
            Check(FileLines.Resolve(newest, "ets2", 1) == null, "a * in a missing folder: nothing");
            Check(FileLines.Resolve("{temp}/../f*.log", "ets2", 1) == null, "a * outside the root: nothing");
            Directory.CreateDirectory(folder);
            try
            {
                Check(FileLines.Resolve(newest, "ets2", 1) == null, "a * that nothing fits: nothing");
                var created = DateTime.UtcNow;
                foreach (var (name, minutes) in new[] { ("f-1-a.log", -2), ("f-1-b.log", -1), ("f-1-c.log", -3), ("f-2-d.log", 0), ("f-1-e.logs", 0), ("f-1-f.txt", 0) })
                {
                    File.WriteAllText(Path.Combine(folder, name), "x\n");
                    File.SetCreationTimeUtc(Path.Combine(folder, name), created.AddMinutes(minutes));
                }
                Check(FileLines.Resolve(newest, "ets2", 1) == Path.Combine(folder, "f-1-b.log"), "a *: the newest log file that fits");

                Directory.CreateDirectory(Path.Combine(folder, "b1"));
                Directory.CreateDirectory(Path.Combine(folder, "b2"));
                Directory.CreateDirectory(Path.Combine(folder, "c"));
                foreach (var (name, minutes) in new[] { ("b1/f-1.log", -2), ("b2/g-1-x.log", -1), ("c/f-1.log", 0) })
                {
                    File.WriteAllText(Path.Combine(folder, name), "x\n");
                    File.SetCreationTimeUtc(Path.Combine(folder, name), created.AddMinutes(minutes));
                }
                Check(FileLines.Resolve("{temp}/" + folderName + "/b*/f*{gamePid}*.log", "ets2", 1) == Path.Combine(folder, "b1", "f-1.log"), "a * in a folder name too");
                Check(FileLines.Resolve("{temp}/tsgps-files-*/b2/g*{gamePid}*x.log", "ets2", 1) == Path.Combine(folder, "b2", "g-1-x.log"), "a folder under a *");

                string entry = FileEntry("s", newest, "x");
                void Poll()
                {
                    FileLines.Asked(FilesRequest(entry));
                    FileLines.Poll("ets2", 1);
                }
                FileLines.Reset();
                Poll();
                var before = FileLines.LinesFor(FilesRequest(entry))["s"];
                File.WriteAllText(Path.Combine(folder, "f-1-g.log"), "x new\n");
                File.SetCreationTimeUtc(Path.Combine(folder, "f-1-g.log"), created.AddMinutes(1));
                Poll();
                var after = FileLines.LinesFor(FilesRequest(entry))["s"];
                Check(before.Lines.SequenceEqual(new[] { "x" }) && after.Session != before.Session && after.Lines.SequenceEqual(new[] { "x new" }),
                    "a newer file that fits: a new session from its start");
                FileLines.Reset();
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        static void FileLinesTail()
        {
            string folderName = "tsgps-files-" + Guid.NewGuid().ToString("N");
            string folder = Path.Combine(Path.GetTempPath(), folderName);
            string path = Path.Combine(folder, "4242.log");
            string template = "{temp}/" + folderName + "/{gamePid}.log";
            string entry = FileEntry("t", template, @"^\[b\]");
            FileLinesV1 Lines(string seen = null) => FileLines.LinesFor(FilesRequest(entry, seen))["t"];
            string Seen(FileLinesV1 lines) => "t:" + lines.Session + ":" + lines.Next;
            void Poll(int pid = 4242)
            {
                FileLines.Asked(FilesRequest(entry));
                FileLines.Poll("ets2", pid);
            }
            void Append(params byte[] bytes)
            {
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    stream.Write(bytes, 0, bytes.Length);
            }

            Directory.CreateDirectory(folder);
            try
            {
                FileLines.Reset();
                FileLines.Asked(FilesRequest(entry));
                var before = Lines();
                Check(before.More && !before.Exists && before.Lines.Count == 0, "asked and not read yet: more, no lines");
                FileLines.Poll("ets2", 4242);
                var missing = Lines();
                Check(!missing.Exists && missing.Lines.Count == 0 && !missing.More, "a missing file: exists false, no lines");

                File.WriteAllText(path, "[a] one\r\n[b] two\r\n[b] thr");
                Poll();
                var first = Lines();
                Check(first.Exists && first.Lines.SequenceEqual(new[] { "[b] two" }) && first.Next == 1 && !first.More,
                    "complete matching lines without the line end; the partial last line waits");
                File.AppendAllText(path, "ee\n[b] caf");
                Append(0xC3);
                Poll();
                Append(0xA9, (byte)'\n');
                Poll();
                var next = Lines(Seen(first));
                Check(next.Session == first.Session && next.Lines.SequenceEqual(new[] { "[b] three", "[b] caf\u00e9" }) && next.Next == 3,
                    "lines split across reads, even inside a character, arrive whole; after the cursor only the new ones");
                Check(Lines(Seen(next)).Lines.Count == 0 && Lines("t:1:0").Lines.Count == 3, "nothing new: no lines; another session's cursor: from the first line");

                Poll(4243);
                var moved = Lines(Seen(next));
                Check(moved.Session != next.Session && !moved.Exists && moved.Lines.Count == 0, "the resolved path changes: a new session");
                Poll();
                var back = Lines(Seen(moved));
                Check(back.Session == moved.Session && back.Exists && back.Lines.Count == 3, "read again from its start");

                File.Delete(path);
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    void Write(string text) { var bytes = Encoding.UTF8.GetBytes(text); stream.Write(bytes, 0, bytes.Length); stream.Flush(); }
                    stream.SetLength(4096);
                    Write("[b] one\n[b] tw");
                    Poll();
                    var reserved = Lines();
                    Check(reserved.Lines.SequenceEqual(new[] { "[b] one" }) && !reserved.More, "a file with reserved space: what is written");
                    Write("o\n");
                    Poll();
                    Check(Lines(Seen(reserved)).Lines.SequenceEqual(new[] { "[b] two" }), "then what is written into that space");
                }
                back = Lines();

                File.WriteAllText(path, "[b] new\n");
                Poll();
                var truncated = Lines(Seen(back));
                Check(truncated.Session != back.Session && truncated.Lines.SequenceEqual(new[] { "[b] new" }), "a shorter file: a new session from its start");

                File.Delete(path);
                File.WriteAllText(path, "[b] replaced one\n[a] x\n[b] replaced two\n", new UTF8Encoding(true));
                Poll();
                var replaced = Lines(Seen(truncated));
                Check(replaced.Session != truncated.Session && replaced.Lines.SequenceEqual(new[] { "[b] replaced one", "[b] replaced two" }),
                    "a replaced file, even a longer one: a new session; a byte order mark is not part of the first line");

                File.AppendAllText(path, string.Concat(Enumerable.Range(0, 250).Select(i => "[b] m" + i + "\n")));
                Poll();
                var page = Lines(Seen(replaced));
                var rest = Lines(Seen(page));
                Check(page.Lines.Count == 200 && page.More && rest.Lines.Count == 50 && !rest.More && rest.Session == replaced.Session,
                    "at most 200 lines a reply, and more says the rest waits");

                Poll();
                Check(Lines(Seen(rest)).Session == rest.Session, "the same patterns again: the same session");
                entry = FileEntry("t", template, @"^\[b\]", @"^\[a\]");
                FileLines.Asked(FilesRequest(entry));
                Check(Lines(Seen(rest)).More, "a new pattern: more until the file is read again");
                FileLines.Poll("ets2", 4242);
                var rescanned = Lines(Seen(rest));
                var all = rescanned.Lines.Concat(Lines(Seen(rescanned)).Lines).ToList();
                Check(rescanned.Session != rest.Session && all.Count == 253 && all[0] == "[b] replaced one" && all[1] == "[a] x",
                    "a new pattern: a new session read from the file's start");

                string tooLong = "[b] " + new string('x', 16 * 1024);
                File.AppendAllText(path, tooLong + "\n[b] short\n" + tooLong + "x");
                Poll();
                File.AppendAllText(path, new string('y', 20 * 1024));
                Poll();
                File.AppendAllText(path, "tail\n[b] after\n");
                Poll();
                var longLines = Lines(Seen(rescanned));
                Check(longLines.Session == rescanned.Session && longLines.Lines.Skip(53).SequenceEqual(new[] { "[b] short", "[b] after" }),
                    "a line over 16 KB is skipped, also one that grows across reads, and no part of it comes back as a line");

                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    entry = FileEntry("t", template, @"^\[b\]", @"^\[a\]", "^z");
                    Poll();
                    var locked = Lines();
                    Check(!locked.More && locked.Lines.Count == 0, "a file that cannot be opened: no lines, and none said to wait");
                }
                Poll();
                Check(Lines().Lines.Count == 200 && Lines().More, "readable again: read from its start");

                GameLogReader.ResetForTest();
                FileLines.Asked(FilesRequest(entry));
                var reset = Lines(Seen(rescanned));
                Check(reset.Session != rescanned.Session && reset.Lines.Count == 0 && !reset.Exists, "a new game process starts every file over");

                FileLines.Asked(FilesRequest(string.Join(",", Enumerable.Range(1, 3).Select(i => FileEntry("n" + i, template, "p")))));
                FileLines.Asked(FilesRequest(FileEntry("n4", template, "p")));
                Check(FileLines.LinesFor(FilesRequest(FileEntry("n4", template, "p"))).Count == 0, "at most 4 files watched at once");
                Check(FileLines.LinesFor(AppRequest.From("d1", name => null)) == null, "null when not asked");
            }
            finally
            {
                FileLines.Reset();
                Directory.Delete(folder, true);
            }
        }

        static void FileLinesJson()
        {
            var empty = JObject.Parse(JsonConvert.SerializeObject(new TelemetryV1(), JsonHelper.RestSettings));
            Check(empty["files"]?.Type == JTokenType.Null && empty["log"]?.Type == JTokenType.Null, "files null when not asked, as log");
            var json = JObject.Parse(JsonConvert.SerializeObject(new TelemetryV1
            {
                Files = new Dictionary<string, FileLinesV1> { ["a-1"] = new FileLinesV1 { Session = 4, Next = 2, Lines = new List<string> { "x" }, More = true, Exists = true } }
            }, JsonHelper.RestSettings));
            var file = json["files"]["a-1"];
            Check(file != null && (int)file["session"] == 4 && (int)file["next"] == 2 && file["lines"].Single().ToString() == "x" && (bool)file["more"] && (bool)file["exists"],
                "files keyed by name: session, next, lines, more, exists");
        }
    }
}
