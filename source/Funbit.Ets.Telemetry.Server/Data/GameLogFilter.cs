using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public static class GameLogFilter
    {
        const int MaxPatterns = 8;
        const int MaxLines = 5000;
        const int MaxLinesPerReply = 200;
        static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(20);
        static readonly TimeSpan AskLasts = TimeSpan.FromSeconds(10);

        static readonly object Lock = new object();
        static readonly Dictionary<string, (Regex Regex, DateTime At)> Patterns = new Dictionary<string, (Regex, DateTime)>();
        static readonly HashSet<string> Refused = new HashSet<string>();
        static readonly List<string> Lines = new List<string>();
        static int _session = new Random().Next(1, int.MaxValue / 2);
        static int _first;
        static bool _rescan;

        public static void Asked(AppRequest request)
        {
            if (request.Log == null)
                return;
            var now = DateTime.UtcNow;
            lock (Lock)
            {
                foreach (var stale in Patterns.Where(p => now - p.Value.At >= AskLasts).Select(p => p.Key).ToList())
                    Patterns.Remove(stale);
                foreach (var pattern in request.Log)
                {
                    if (Patterns.TryGetValue(pattern, out var known))
                    {
                        Patterns[pattern] = (known.Regex, now);
                        continue;
                    }
                    if (Patterns.Count >= MaxPatterns || Refused.Contains(pattern))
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
                    Patterns[pattern] = (regex, now);
                    _rescan = true;
                }
            }
        }

        public static LogV1 LinesFor(AppRequest request)
        {
            if (request.Log == null)
                return null;
            lock (Lock)
            {
                int from = request.LogSession == _session ? Math.Max(request.LogNext, _first) : _first;
                from = Math.Min(from, _first + Lines.Count);
                var lines = Lines.Skip(from - _first).Take(MaxLinesPerReply).ToList();
                return new LogV1 { Session = _session, Next = from + lines.Count, Lines = lines, More = _rescan || from + lines.Count < _first + Lines.Count };
            }
        }

        public static bool TakeRescan()
        {
            lock (Lock)
            {
                if (!_rescan)
                    return false;
                _rescan = false;
                NewSession();
                return true;
            }
        }

        public static void Reset()
        {
            lock (Lock)
                NewSession();
        }

        static void NewSession()
        {
            _session++;
            _first = 0;
            Lines.Clear();
        }

        static void Refuse(string pattern)
        {
            if (Refused.Count >= 64)
                Refused.Clear();
            Refused.Add(pattern);
        }

        public static void Add(IEnumerable<string> lines)
        {
            List<KeyValuePair<string, (Regex Regex, DateTime At)>> patterns;
            int session;
            lock (Lock)
            {
                if (Patterns.Count == 0)
                    return;
                patterns = Patterns.ToList();
                session = _session;
            }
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
                        if (!pattern.Value.Regex.IsMatch(line))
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
            lock (Lock)
            {
                foreach (var pattern in slow)
                {
                    Patterns.Remove(pattern);
                    Refuse(pattern);
                }
                if (session != _session)
                    return;
                Lines.AddRange(matched);
                if (Lines.Count > MaxLines)
                {
                    int drop = Lines.Count - MaxLines;
                    Lines.RemoveRange(0, drop);
                    _first += drop;
                }
            }
        }
    }
}
