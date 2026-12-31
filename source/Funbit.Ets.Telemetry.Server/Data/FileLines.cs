using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public static class FileLines
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const int MaxFiles = 4;
        const int MaxPatterns = 8;
        const int MaxLines = 5000;
        const int MaxLinesPerReply = 200;
        const int MaxReadBytes = 1024 * 1024;
        const int MaxLineBytes = 16 * 1024;
        const string PidPlaceholder = "{gamePid}";
        static readonly string[] Roots = { "{temp}", "{gameDocuments}" };
        // Only log files: any other text file under a root stays out of reach.
        const string Extension = ".log";
        // A * after the first character of a folder or file name stands for any text: the newest file that fits is read.
        static readonly Regex SegmentRegex = new Regex(@"^(?:[A-Za-z0-9._ -]|\{gamePid\})(?:[A-Za-z0-9._ *-]|\{gamePid\})*\z", RegexOptions.Compiled);
        static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(20);
        static readonly TimeSpan AskLasts = TimeSpan.FromSeconds(10);

        class Watched
        {
            public string Template;
            public readonly Dictionary<string, (Regex Regex, DateTime At)> Patterns = new Dictionary<string, (Regex, DateTime)>();
            public DateTime At;
            public bool Rescan = true;
            public int Session;
            public int First;
            public readonly List<string> Lines = new List<string>();
            public bool Exists;
            public bool Unread;

            public string Logged;
            public string Failure;
            public int Read;
            public int Matched;
            public string LastLine;
            public bool Summed;

            public string Path;
            public string Id;
            public long Offset;
            public byte[] Remainder = new byte[0];

            public void Rewind()
            {
                Path = null;
                Id = null;
                Offset = 0;
                Remainder = new byte[0];
            }
        }

        static readonly object Lock = new object();
        static readonly Dictionary<string, Watched> Files = new Dictionary<string, Watched>();
        static readonly HashSet<string> Refused = new HashSet<string>();
        static int _session = new Random().Next(1, int.MaxValue / 2);

        public static bool IsTemplate(string template)
        {
            var root = Roots.FirstOrDefault(r => template.StartsWith(r, StringComparison.Ordinal));
            if (root == null || template.Length == root.Length || (template[root.Length] != '/' && template[root.Length] != '\\')
                || template.Contains(".."))
                return false;
            return template.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)
                && template.Substring(root.Length + 1).Split('/', '\\').All(SegmentRegex.IsMatch);
        }

        public static string Resolve(string template, string game, int pid)
        {
            var root = Roots.FirstOrDefault(r => template.StartsWith(r, StringComparison.Ordinal));
            if (root == null || pid <= 0)
                return null;
            string folder = root == "{temp}" ? GameHomeResolver.GetTemp() : GameProfileScanner.GetDocumentsRoot(game);
            if (folder == null)
                return null;
            folder = Path.GetFullPath(folder).TrimEnd('\\') + "\\";
            string rest = template.Substring(root.Length).TrimStart('/', '\\').Replace(PidPlaceholder, pid.ToString(CultureInfo.InvariantCulture));
            if (rest.Contains("*"))
                return Newest(folder, rest.Split('/', '\\'));
            string path = Path.GetFullPath(folder + rest);
            return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? path : null;
        }

        static string Newest(string root, string[] segments)
        {
            IEnumerable<DirectoryInfo> folders = new[] { new DirectoryInfo(root) };
            foreach (var segment in segments.Take(segments.Length - 1))
                folders = folders.Where(f => f.Exists).SelectMany(f => segment.Contains("*")
                    ? f.EnumerateDirectories(segment)
                    : new[] { new DirectoryInfo(Path.Combine(f.FullName, segment)) });
            return folders.Where(f => f.Exists).SelectMany(f => f.EnumerateFiles(segments.Last()))
                .Where(f => f.FullName.StartsWith(root, StringComparison.OrdinalIgnoreCase) && f.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.CreationTimeUtc).FirstOrDefault()?.FullName;
        }

        public static void Asked(AppRequest request)
        {
            if (request.Files == null)
                return;
            var now = DateTime.UtcNow;
            lock (Lock)
            {
                DropStale(now);
                foreach (var ask in request.Files)
                {
                    if (!Files.TryGetValue(ask.Name, out var file))
                    {
                        if (Files.Count >= MaxFiles)
                            continue;
                        Files[ask.Name] = file = new Watched { Template = ask.Template, Session = ++_session };
                    }
                    file.At = now;
                    if (file.Template != ask.Template)
                    {
                        file.Template = ask.Template;
                        file.Rescan = true;
                    }
                    foreach (var stale in file.Patterns.Where(p => now - p.Value.At >= AskLasts).Select(p => p.Key).ToList())
                        file.Patterns.Remove(stale);
                    foreach (var pattern in ask.Patterns)
                    {
                        if (file.Patterns.TryGetValue(pattern, out var known))
                        {
                            file.Patterns[pattern] = (known.Regex, now);
                            continue;
                        }
                        if (file.Patterns.Count >= MaxPatterns || Refused.Contains(pattern))
                            continue;
                        Regex regex;
                        try
                        {
                            regex = new Regex(pattern, RegexOptions.CultureInvariant, MatchTimeout);
                        }
                        catch (ArgumentException)
                        {
                            Refuse(pattern);
                            continue;
                        }
                        file.Patterns[pattern] = (regex, now);
                        file.Rescan = true;
                    }
                }
            }
        }

        public static Dictionary<string, FileLinesV1> LinesFor(AppRequest request)
        {
            if (request.Files == null)
                return null;
            var result = new Dictionary<string, FileLinesV1>();
            lock (Lock)
            {
                foreach (var ask in request.Files)
                {
                    if (!Files.TryGetValue(ask.Name, out var file))
                        continue;
                    int from = ask.Session == file.Session ? Math.Max(ask.Next, file.First) : file.First;
                    from = Math.Min(from, file.First + file.Lines.Count);
                    var lines = file.Lines.Skip(from - file.First).Take(MaxLinesPerReply).ToList();
                    result[ask.Name] = new FileLinesV1
                    {
                        Session = file.Session,
                        Next = from + lines.Count,
                        Lines = lines,
                        More = file.Rescan || file.Unread || from + lines.Count < file.First + file.Lines.Count,
                        Exists = file.Exists
                    };
                }
            }
            return result;
        }

        public static void Reset()
        {
            lock (Lock)
                Files.Clear();
        }

        public static void Poll(string game, int pid)
        {
            List<KeyValuePair<string, Watched>> files;
            lock (Lock)
            {
                DropStale(DateTime.UtcNow);
                files = Files.ToList();
            }
            foreach (var file in files)
            {
                try
                {
                    Read(file.Key, file.Value, game, pid);
                }
                catch (Exception ex)
                {
                    lock (Lock)
                        file.Value.Unread = false;
                    Log.Debug($"[{game}] File {file.Key} read failed", ex);
                    if (file.Value.Failure != ex.Message)
                    {
                        file.Value.Failure = ex.Message;
                        Log.WarnFormat("[{0}] File {1} read failed: {2}", game, file.Key, ex.Message);
                    }
                }
            }
        }

        static void Note(string name, Watched file, string game, string state)
        {
            if (file.Logged == state)
                return;
            file.Logged = state;
            Log.InfoFormat("[{0}] File {1}: {2}", game, name, state);
        }

        static void Read(string name, Watched file, string game, int pid)
        {
            string template;
            List<KeyValuePair<string, Regex>> patterns;
            lock (Lock)
            {
                template = file.Template;
                patterns = file.Patterns.Select(p => new KeyValuePair<string, Regex>(p.Key, p.Value.Regex)).ToList();
                if (file.Rescan)
                {
                    file.Rescan = false;
                    Restart(file);
                }
            }

            string path = Resolve(template, game, pid);
            if (path == null || !File.Exists(path))
            {
                if (file.Id != null)
                    lock (Lock)
                        Restart(file);
                if (pid > 0)
                    Note(name, file, game, path == null ? "no path for " + template : "not found at " + path);
                Commit(file, false, false, new List<string>(), new HashSet<string>());
                return;
            }

            bool unread;
            var lines = new List<string>();
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                string id = FileId(stream.SafeFileHandle);
                if (file.Id != null && (file.Path != path || file.Id != id || stream.Length < file.Offset))
                    lock (Lock)
                        Restart(file);
                file.Path = path;
                file.Id = id;
                bool fromStart = file.Offset == file.Remainder.Length;
                stream.Seek(file.Offset, SeekOrigin.Begin);
                var buffer = new byte[file.Remainder.Length + Math.Min(stream.Length - file.Offset, MaxReadBytes)];
                Array.Copy(file.Remainder, buffer, file.Remainder.Length);
                int length = file.Remainder.Length, n;
                while (length < buffer.Length && (n = stream.Read(buffer, length, buffer.Length - length)) > 0)
                    length += n;
                int read = length;
                // Zeros at the end: space the writer reserved and has not filled yet.
                while (length > file.Remainder.Length && buffer[length - 1] == 0)
                    length--;
                file.Offset += length - file.Remainder.Length;
                unread = length == read && stream.Length > file.Offset;
                Array.Resize(ref buffer, length);

                int end = Array.LastIndexOf(buffer, (byte)'\n') + 1;
                file.Remainder = new byte[Math.Min(length - end, MaxLineBytes + 1)];
                Array.Copy(buffer, end, file.Remainder, 0, file.Remainder.Length);
                int start = fromStart && end >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF ? 3 : 0;
                for (int newline; start < end; start = newline + 1)
                {
                    newline = Array.IndexOf(buffer, (byte)'\n', start, end - start);
                    if (newline - start <= MaxLineBytes)
                        lines.Add(Encoding.UTF8.GetString(buffer, start, newline - start).TrimEnd('\r'));
                }
            }
            Note(name, file, game, "reading " + path);

            var matched = new List<string>();
            var slow = new HashSet<string>();
            foreach (var line in lines)
            {
                foreach (var pattern in patterns)
                {
                    if (slow.Contains(pattern.Key))
                        continue;
                    try
                    {
                        if (!pattern.Value.IsMatch(line))
                            continue;
                        matched.Add(line);
                        break;
                    }
                    catch (RegexMatchTimeoutException)
                    {
                        slow.Add(pattern.Key);
                    }
                }
            }
            if (slow.Count > 0)
                Log.WarnFormat("[{0}] File {1}: {2} pattern(s) dropped, too slow", game, name, slow.Count);
            Sum(name, file, game, patterns.Count, unread, lines, matched.Count);
            Commit(file, true, unread, matched, slow);
        }

        static void Sum(string name, Watched file, string game, int patterns, bool unread, List<string> lines, int matched)
        {
            bool none = file.Matched == 0;
            file.Read += lines.Count;
            file.Matched += matched;
            if (lines.Count > 0)
                file.LastLine = lines[lines.Count - 1];
            if (!file.Summed && !unread && file.Read > 0)
            {
                file.Summed = true;
                string last = file.Matched == 0 && file.LastLine != null
                    ? "; last line: " + (file.LastLine.Length > 200 ? file.LastLine.Substring(0, 200) : file.LastLine)
                    : "";
                Log.InfoFormat("[{0}] File {1}: {2} lines, {3} match {4} pattern(s){5}", game, name, file.Read, file.Matched, patterns, last);
            }
            else if (file.Summed && none && file.Matched > 0)
                Log.InfoFormat("[{0}] File {1}: first match after {2} lines", game, name, file.Read);
        }

        static void Commit(Watched file, bool exists, bool unread, List<string> matched, HashSet<string> slow)
        {
            lock (Lock)
            {
                foreach (var pattern in slow)
                {
                    file.Patterns.Remove(pattern);
                    Refuse(pattern);
                }
                file.Exists = exists;
                file.Unread = unread;
                file.Lines.AddRange(matched);
                if (file.Lines.Count > MaxLines)
                {
                    int drop = file.Lines.Count - MaxLines;
                    file.Lines.RemoveRange(0, drop);
                    file.First += drop;
                }
            }
        }

        static void Restart(Watched file)
        {
            file.Session = ++_session;
            file.First = 0;
            file.Lines.Clear();
            file.Unread = true;
            file.Read = 0;
            file.Matched = 0;
            file.LastLine = null;
            file.Summed = false;
            file.Rewind();
        }

        static void DropStale(DateTime now)
        {
            foreach (var stale in Files.Where(f => now - f.Value.At >= AskLasts).Select(f => f.Key).ToList())
                Files.Remove(stale);
        }

        static void Refuse(string pattern)
        {
            if (Refused.Count >= 64)
                Refused.Clear();
            Refused.Add(pattern);
        }

        static string FileId(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException("GetFileInformationByHandle failed", Marshal.GetHRForLastWin32Error());
            return info.VolumeSerialNumber + ":" + info.FileIndexHigh + ":" + info.FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct FileInformation
        {
            public uint FileAttributes;
            public FILETIME CreationTime;
            public FILETIME LastAccessTime;
            public FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
    }
}
