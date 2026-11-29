using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Funbit.Ets.Telemetry.Server.Helpers;
using Newtonsoft.Json.Linq;
using SCSSdkClient;
using SIIDecryptSharp;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public static class SaveWatcher
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        const int IntervalMs = 100;
        const int IdleIntervalMs = 1000;
        const int MaxReadAttempts = 3;
        static readonly TimeSpan ScanInterval = TimeSpan.FromMilliseconds(500);
        static readonly TimeSpan QuietFor = TimeSpan.FromMilliseconds(300);
        static readonly TimeSpan AskLasts = TimeSpan.FromSeconds(1);
        static readonly TimeSpan PathsRereadAfter = TimeSpan.FromSeconds(5);

        class Ask
        {
            public List<SavePath> Paths;
            public DateTime After;
            public DateTime At;
            public string SaveDir;
        }

        class Read
        {
            public int Id;
            public string FullName;
            public DateTime WrittenAt;
            public string PathsKey;
            public JObject Values;
            public BSII_DecodeReport Decode;
            public Exception Error;
            public long Milliseconds;
        }

        static readonly object Lock = new object();
        static readonly Dictionary<string, Ask> Asks = new Dictionary<string, Ask>();
        static int _nextId = new Random().Next(1, int.MaxValue / 2);
        static Thread _thread;
        static volatile Read _read;
        static volatile SaveFailedReadV1 _failedRead;
        static Task<Read> _reading;
        static string _saveDir;
        static DateTime _lastScan;
        static DateTime _lastReadStart;
        static string _failedPath;
        static DateTime _failedWrittenAt;
        static int _failedAttempts;
        static string _lastError;

        public static void Start()
        {
            if (_thread != null)
                return;
            _thread = new Thread(Loop) { IsBackground = true, Name = "SaveWatcher", Priority = ThreadPriority.BelowNormal };
            _thread.Start();
        }

        public static void Asked(AppRequest request, string saveDir)
        {
            if (request.Save == null)
                return;
            lock (Lock)
                Asks[request.DeviceId ?? ""] = new Ask
                {
                    Paths = request.Save,
                    After = request.SaveAfter > 0 ? FromUnixMs(request.SaveAfter) : DateTime.MinValue,
                    At = DateTime.UtcNow,
                    SaveDir = saveDir
                };
        }

        public static SaveReadV1 ReadFor(AppRequest request)
        {
            var read = _read;
            if (request.Save == null || read == null)
                return null;
            var result = new SaveReadV1 { Id = read.Id, Slot = SlotOf(read.FullName), Time = ToUnixMs(read.WrittenAt) };
            if (request.SaveSeen != read.Id)
            {
                result.Values = new JObject();
                foreach (var path in request.Save)
                    if (read.Values.TryGetValue(path.Text, out var value))
                        result.Values[path.Text] = value;
                result.Decode = DecodeOf(read.Decode);
            }
            return result;
        }

        public static SaveFailedReadV1 FailedReadFor(AppRequest request) => request.Save == null ? null : _failedRead;

        public static SaveDecodeV1 DecodeOf(BSII_DecodeReport report)
        {
            if (report == null || report.Clean)
                return null;
            return new SaveDecodeV1
            {
                UnknownTypes = report.UnknownTypes.Select(u => new SaveUnknownTypeV1
                {
                    Type = "0x" + u.Type.ToString("X2"),
                    Unit = u.Unit,
                    Field = u.Field,
                    ReadAs = u.ReadAs
                }).ToList(),
                SkippedBytes = report.SkippedBytes,
                SkippedSpans = report.SkippedSpans
            };
        }

        public static SaveFailedReadV1 FailedReadOf(string fullName, DateTime writtenAt, Exception error) =>
            new SaveFailedReadV1 { Slot = SlotOf(fullName), Time = ToUnixMs(writtenAt), Error = error.GetType().Name };

        static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static long ToUnixMs(DateTime utc) => (long)(utc - UnixEpoch).TotalMilliseconds;

        static DateTime FromUnixMs(long ms) => UnixEpoch.AddMilliseconds(ms);

        static string SlotOf(string fullName) => Path.GetFileName(Path.GetDirectoryName(fullName));

        static void Loop()
        {
            while (true)
            {
                bool running = Ets2ProcessHelper.IsEts2Running;
                try
                {
                    Tick(running);
                    _lastError = null;
                }
                catch (Exception ex)
                {
                    string error = ex.GetType().Name + ": " + ex.Message;
                    if (error != _lastError)
                        Log.Warn("Save watch failed; retrying silently", ex);
                    _lastError = error;
                }
                Thread.Sleep(running ? IntervalMs : IdleIntervalMs);
            }
        }

        static void Tick(bool running)
        {
            var scs = running ? ScsTelemetryDataReader.Instance.Sample(TimeSpan.FromMilliseconds(IntervalMs)) : null;
            string game = scs?.Game == SCSGame.Ats ? "ats" : "ets2";
            var now = DateTime.UtcNow;
            List<SavePath> paths;
            DateTime after;
            string saveDir;
            lock (Lock)
            {
                foreach (var stale in Asks.Where(a => now - a.Value.At >= AskLasts).Select(a => a.Key).ToList())
                    Asks.Remove(stale);
                var asks = Asks.Values.ToList();
                saveDir = scs?.SdkActive != true ? null : asks.Count > 0 ? asks.OrderByDescending(a => a.At).First().SaveDir : _saveDir;
                paths = asks.SelectMany(a => a.Paths).GroupBy(p => p.Text).Select(g => g.First()).OrderBy(p => p.Text, StringComparer.Ordinal).ToList();
                after = asks.Count > 0 ? asks.Min(a => a.After) : DateTime.MinValue;
            }
            if (saveDir != _saveDir)
            {
                _saveDir = saveDir;
                _read = null;
                _failedRead = null;
                _reading = null;
            }
            if (_reading?.IsCompleted == true)
            {
                var done = _reading;
                _reading = null;
                Take(done.Result, game);
            }

            if (paths.Count == 0)
                return;
            if (_reading != null || saveDir == null || now - _lastScan < ScanInterval)
                return;
            _lastScan = now;
            var newest = NewestSave(saveDir, now);
            if (newest == null)
                return;
            var writtenAt = newest.LastWriteTimeUtc;
            string pathsKey = string.Join(";", paths.Select(p => p.Text));
            var read = _read;
            bool sameSave = read != null && read.FullName == newest.FullName && read.WrittenAt == writtenAt;
            if (writtenAt <= after || sameSave && (read.PathsKey == pathsKey || now - _lastReadStart < PathsRereadAfter))
                return;
            if (newest.FullName == _failedPath && writtenAt == _failedWrittenAt && _failedAttempts >= MaxReadAttempts)
                return;
            _lastReadStart = now;
            _reading = Task.Run(() => ReadSave(newest.FullName, writtenAt, paths, pathsKey));
        }

        static FileInfo NewestSave(string saveDir, DateTime now)
        {
            FileInfo newest;
            try
            {
                if (!Directory.Exists(saveDir))
                    return null;
                newest = Directory.EnumerateDirectories(saveDir)
                    .Select(slot => new FileInfo(Path.Combine(slot, "game.sii")))
                    .Where(file => file.Exists)
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
            return newest == null || now - newest.LastWriteTimeUtc < QuietFor ? null : newest;
        }

        static Read ReadSave(string fullName, DateTime writtenAt, List<SavePath> paths, string pathsKey)
        {
            var read = new Read { FullName = fullName, WrittenAt = writtenAt, PathsKey = pathsKey };
            var timer = Stopwatch.StartNew();
            try
            {
                using (var reader = new StreamReader(new MemoryStream(Decryptor.Decrypt(fullName, out read.Decode)), Encoding.UTF8))
                    read.Values = SaveReader.Read(reader, paths);
            }
            catch (Exception ex)
            {
                read.Error = ex;
            }
            read.Milliseconds = timer.ElapsedMilliseconds;
            return read;
        }

        static void Take(Read read, string game)
        {
            if (read.Error != null)
            {
                _failedAttempts = read.FullName == _failedPath && read.WrittenAt == _failedWrittenAt ? _failedAttempts + 1 : 1;
                _failedPath = read.FullName;
                _failedWrittenAt = read.WrittenAt;
                if (_failedAttempts >= MaxReadAttempts)
                {
                    Log.Warn($"[{game}] Could not read '{read.FullName}'", read.Error);
                    _failedRead = FailedReadOf(read.FullName, read.WrittenAt, read.Error);
                }
                return;
            }
            read.Id = Interlocked.Increment(ref _nextId);
            _read = read;
            _failedRead = null;
            Log.InfoFormat("[{0}] Read save {1} in {2} ms", game, SlotOf(read.FullName), read.Milliseconds);
        }
    }
}
