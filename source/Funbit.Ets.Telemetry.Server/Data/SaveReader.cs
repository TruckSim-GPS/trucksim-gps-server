using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public class SavePath
    {
        static readonly Regex Syntax = new Regex(@"^(\w+)\.(\w+(?:>\w+){0,7}(?:,\w+){0,15})$", RegexOptions.Compiled);
        const int MaxPaths = 32;

        public string Text { get; private set; }
        public string Unit { get; private set; }
        public string[] Steps { get; private set; }
        public string[] Keys { get; private set; }

        public static SavePath Parse(string text)
        {
            var match = Syntax.Match(text ?? "");
            if (!match.Success)
                return null;
            var steps = match.Groups[2].Value.Split('>');
            var last = steps[steps.Length - 1].Split(',');
            return new SavePath
            {
                Text = text,
                Unit = match.Groups[1].Value,
                Steps = steps.Take(steps.Length - 1).ToArray(),
                Keys = last
            };
        }

        public static List<SavePath> ParseList(string text)
        {
            return (text ?? "").Split(';').Select(p => Parse(p.Trim())).Where(p => p != null).Take(MaxPaths).ToList();
        }
    }

    public static class SaveReader
    {
        const int MaxArrayItems = 1 << 20;
        const int MaxValues = 100000;

        class Unit
        {
            public readonly Dictionary<string, string> Values = new Dictionary<string, string>();
            public readonly Dictionary<string, List<string>> Arrays = new Dictionary<string, List<string>>();
        }

        // A plain-text save caught mid-write lacks its closing brace and is rejected rather than read in part.
        public static JObject Read(TextReader reader, IReadOnlyCollection<SavePath> paths)
        {
            var keys = new HashSet<string>(paths.SelectMany(p => p.Steps.Concat(p.Keys)));
            var rootTypes = new HashSet<string>(paths.Select(p => p.Unit));
            var units = new Dictionary<string, Unit>();
            var roots = new Dictionary<string, Unit>();
            Unit current = null;
            string currentId = null;
            bool inUnit = false, closed = false;
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line == "}")
                {
                    closed |= !inUnit;
                    inUnit = false;
                    current = null;
                    continue;
                }
                if (!inUnit)
                {
                    int separator = line.IndexOf(" : ", StringComparison.Ordinal);
                    if (separator <= 0 || !line.EndsWith(" {", StringComparison.Ordinal))
                        continue;
                    inUnit = true;
                    currentId = line.Substring(separator + 3, line.Length - separator - 5);
                    string type = line.Substring(0, separator);
                    if (rootTypes.Contains(type) && !roots.ContainsKey(type))
                        roots[type] = units[currentId] = current = new Unit();
                    continue;
                }
                if (line.Length < 2 || line[0] != ' ')
                    continue;
                int colon = line.IndexOf(": ", StringComparison.Ordinal);
                if (colon <= 1)
                    continue;
                string key = line.Substring(1, colon - 1);
                int bracket = key.IndexOf('[');
                string name = bracket < 0 ? key : key.Substring(0, bracket);
                if (!keys.Contains(name))
                    continue;
                if (current == null)
                    units[currentId] = current = new Unit();
                string value = line.Substring(colon + 2).Trim();
                if (bracket < 0)
                {
                    current.Values[key] = value;
                    continue;
                }
                if (!current.Arrays.TryGetValue(name, out var items))
                    current.Arrays[name] = items = new List<string>();
                if (key.EndsWith("]") && int.TryParse(key.Substring(bracket + 1, key.Length - bracket - 2), out int index) && index >= 0 && index < MaxArrayItems)
                {
                    while (items.Count <= index)
                        items.Add(null);
                    items[index] = value;
                }
                else
                    items.Add(value);
            }
            if (!closed)
                throw new InvalidDataException("The save ends before its closing brace");

            var walk = new Walker { Units = units };
            var result = new JObject();
            foreach (var path in paths)
                result[path.Text] = roots.TryGetValue(path.Unit, out var root) ? walk.Walk(root, path, 0) : JValue.CreateNull();
            return result;
        }

        class Walker
        {
            public Dictionary<string, Unit> Units;
            int _values;

            public JToken Walk(Unit unit, SavePath path, int step)
            {
                if (step == path.Steps.Length)
                {
                    if (path.Keys.Length == 1)
                        return ValueOf(unit, path.Keys[0]);
                    var fields = new JObject();
                    foreach (var key in path.Keys)
                        fields[key] = ValueOf(unit, key);
                    return fields;
                }
                return Follow(ValueOf(unit, path.Steps[step]), path, step + 1);
            }

            JToken Follow(JToken ids, SavePath path, int step)
            {
                if (ids is JArray array)
                    return new JArray(array.Select(item => Follow(item, path, step)));
                string id = ids.Type == JTokenType.String ? (string)ids : null;
                return id != null && Units.TryGetValue(id, out var unit) ? Walk(unit, path, step) : JValue.CreateNull();
            }

            JToken ValueOf(Unit unit, string key)
            {
                if (unit.Arrays.TryGetValue(key, out var items))
                {
                    Count(items.Count);
                    return new JArray(items.Select(Raw));
                }
                Count(1);
                return unit.Values.TryGetValue(key, out var value) ? Raw(value) : JValue.CreateNull();
            }

            void Count(int values)
            {
                _values += values;
                if (_values > MaxValues)
                    throw new InvalidDataException("The paths reach more than " + MaxValues + " values");
            }
        }

        static JToken Raw(string value) => value == null || value == "null" ? JValue.CreateNull() : new JValue(value);
    }
}
