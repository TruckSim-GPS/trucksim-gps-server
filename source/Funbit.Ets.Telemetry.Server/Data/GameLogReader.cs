using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public static class GameLogReader
    {
        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(
            MethodBase.GetCurrentMethod().DeclaringType);

        static readonly Regex LogCreatedRegex = new Regex(
            @"log created on : \w+ (\w+ \d+ \d{4} @ \d{2}:\d{2}:\d{2})", RegexOptions.Compiled);

        static int _pid;
        static DateTime? _processStart;
        static bool _logCurrent;
        static long _logOffset;
        static byte[] _remainder = new byte[0];

        public static void Poll(string game)
        {
            try
            {
                var processes = Process.GetProcessesByName(game == "ats" ? "amtrucks" : "eurotrucks2");
                try
                {
                    if (processes.Length == 0)
                    {
                        Reset(0, null);
                        return;
                    }
                    var process = processes[0];
                    if (process.Id != _pid)
                        Reset(process.Id, ReadProcessStart(game, process.Id));
                    GameModules.Poll(game, process);
                }
                finally
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
                ReadLog(Path.Combine(GameProfileScanner.GetDocumentsRoot(game), "game.log.txt"));
            }
            catch (Exception ex)
            {
                Log.Debug("Game log read failed", ex);
            }
            FileLines.Poll(game, _pid);
        }

        static void Reset(int pid, DateTime? processStart)
        {
            _pid = pid;
            _processStart = processStart;
            GameModules.Reset();
            FileLines.Reset();
            ResetLog();
        }

        static void ResetLog()
        {
            _logCurrent = false;
            _logOffset = 0;
            _remainder = new byte[0];
            GameLogFilter.Reset();
        }

        static DateTime? ReadProcessStart(string game, int pid)
        {
            try
            {
                using (var searcher = new ManagementObjectSearcher(
                           $"SELECT CreationDate FROM Win32_Process WHERE ProcessId = {pid}"))
                using (var processes = searcher.Get())
                {
                    foreach (ManagementBaseObject process in processes)
                    {
                        using (process)
                        {
                            var date = process["CreationDate"] as string;
                            if (date == null)
                                break;
                            var start = ManagementDateTimeConverter.ToDateTime(date);
                            Log.InfoFormat("[{0}] Game process {1} started at {2:HH:mm:ss}", game, pid, start);
                            return start;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"[{game}] Could not read the start time of process {pid}", ex);
            }
            Log.InfoFormat("[{0}] Game process {1} start time unknown; game.log is read without a freshness check",
                game, pid);
            return null;
        }

        public static void ReadLog(string logPath, DateTime? processStart = null)
        {
            if (processStart != null)
                _processStart = processStart;
            if (!File.Exists(logPath))
                return;

            byte[] buffer;
            using (var stream = File.Open(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length < _logOffset)
                    ResetLog();
                if (!_logCurrent)
                {
                    if (!IsCurrentSessionLog(stream))
                        return;
                    _logCurrent = true;
                }
                if (GameLogFilter.TakeRescan() && _logOffset > _remainder.Length)
                {
                    stream.Seek(0, SeekOrigin.Begin);
                    var seen = new byte[_logOffset - _remainder.Length];
                    int length = 0, n;
                    while (length < seen.Length && (n = stream.Read(seen, length, seen.Length - length)) > 0)
                        length += n;
                    GameLogFilter.Add(Encoding.UTF8.GetString(seen, 0, length).Split('\n').Select(l => l.TrimEnd('\r')));
                }
                if (stream.Length == _logOffset)
                    return;
                stream.Seek(_logOffset, SeekOrigin.Begin);
                buffer = new byte[_remainder.Length + stream.Length - _logOffset];
                Array.Copy(_remainder, buffer, _remainder.Length);
                int read = stream.Read(buffer, _remainder.Length, buffer.Length - _remainder.Length);
                _logOffset += read;
                Array.Resize(ref buffer, _remainder.Length + read);
            }

            // Decode complete lines only; a partial line stays as bytes for the next read.
            int end = Array.LastIndexOf(buffer, (byte)'\n') + 1;
            _remainder = buffer.Skip(end).ToArray();
            GameLogFilter.Add(Encoding.UTF8.GetString(buffer, 0, end).Split('\n').Select(l => l.TrimEnd('\r')));
        }

        public static void ResetForTest() => Reset(0, null);

        // A log older than the running game belongs to the previous session and is about to be rewritten.
        static bool IsCurrentSessionLog(Stream stream)
        {
            if (_processStart == null)
                return true;
            var head = new byte[256];
            int read = stream.Read(head, 0, head.Length);
            var match = LogCreatedRegex.Match(Encoding.UTF8.GetString(head, 0, read));
            if (!match.Success)
                return read == head.Length;
            DateTime created;
            if (!DateTime.TryParseExact(match.Groups[1].Value, "MMMM d yyyy '@' HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out created))
                return true;
            return created >= _processStart.Value.AddSeconds(-2);
        }
    }
}
