using System;
using System.Collections.Generic;
using System.Linq;

namespace SIIDecryptSharp
{
    internal class BSII_StructDef
    {
        public uint Id;
        public string Name;
        public uint[] Types;
        public string[] Names;
        public Dictionary<uint, string>[] Ordinals;
    }

    public class BSII_UnknownType
    {
        public uint Type;
        public string Unit;
        public string Field;
        public string ReadAs;
    }

    public class BSII_DecodeReport
    {
        public readonly List<BSII_UnknownType> UnknownTypes = new List<BSII_UnknownType>();
        public int SkippedBytes;
        public int SkippedSpans;

        public bool Clean => UnknownTypes.Count == 0 && SkippedSpans == 0;
    }

    internal class BSII_LaidOutBlock
    {
        public BSII_StructDef Def;
        public int Start;
        public int[] Offsets;
    }

    internal class BSII_Layout
    {
        const int Str = 100, Id = 101, Array = 1000;
        const int MaxReadings = 256, ChainBlocks = 4;
        static readonly int[] Scalars = { 1, 2, 4, 8, 12, 16, 20, 24, 28, 32, 36, 40, 48, 64, Str, Id };
        const int AllScalars = (1 << 16) - 1;

        static readonly Dictionary<uint, int> Known = new Dictionary<uint, int>
        {
            { 0x01, Str }, { 0x02, Array + Str }, { 0x03, 8 }, { 0x04, Array + 8 }, { 0x05, 4 }, { 0x06, Array + 4 },
            { 0x07, 8 }, { 0x08, Array + 8 }, { 0x09, 12 }, { 0x0A, Array + 12 }, { 0x11, 12 }, { 0x12, Array + 12 },
            { 0x17, 16 }, { 0x18, Array + 16 }, { 0x19, 32 }, { 0x1A, Array + 32 }, { 0x25, 4 }, { 0x26, Array + 4 },
            { 0x27, 4 }, { 0x28, Array + 4 }, { 0x29, 2 }, { 0x2A, Array + 2 }, { 0x2B, 2 }, { 0x2C, Array + 2 },
            { 0x2F, 4 }, { 0x31, 8 }, { 0x32, Array + 8 }, { 0x33, 8 }, { 0x34, Array + 8 }, { 0x35, 1 },
            { 0x36, Array + 1 }, { 0x37, 4 }, { 0x39, Id }, { 0x3A, Array + Id }, { 0x3B, Id }, { 0x3C, Array + Id },
            { 0x3D, Id }, { 0x3E, Array + Id }, { 0x41, 8 },
        };

        readonly byte[] b;
        readonly Dictionary<uint, BSII_StructDef> defs;
        readonly HashSet<uint> confirmed = new HashSet<uint>();
        readonly Dictionary<uint, int> shapes;
        readonly int[] resolved = new int[256];
        List<Hyp> alts = new List<Hyp> { Hyp.Empty };

        public readonly List<BSII_LaidOutBlock> Blocks = new List<BSII_LaidOutBlock>();
        public readonly List<string> Notes = new List<string>();

        public BSII_Layout(byte[] bytes, uint version)
        {
            b = bytes;
            shapes = new Dictionary<uint, int>(Known);
            if (version == 1)
            {
                shapes[0x19] = 24;
                shapes[0x1A] = Array + 24;
            }
            Resolve();
            defs = Prescan(bytes);
        }

        public void Read()
        {
            int known;
            do
            {
                known = shapes.Count;
                Blocks.Clear();
                alts = new List<Hyp> { Hyp.Empty };
                partial = false;
                ReadPass(out skippedBytes, out skippedSpans);
            }
            while ((skippedSpans > 0 || partial) && shapes.Count > known);
            if (skippedSpans > 0)
                Notes.Add($"BSII: skipped {skippedBytes} bytes in {skippedSpans} places");
        }

        int skippedBytes, skippedSpans;

        public BSII_DecodeReport Report()
        {
            var report = new BSII_DecodeReport { SkippedBytes = skippedBytes, SkippedSpans = skippedSpans };
            var seen = new HashSet<uint>();
            foreach (var def in defs.Values)
                for (int i = 0; i < def.Types.Length; i++)
                {
                    uint t = def.Types[i];
                    if (Known.ContainsKey(t) || !seen.Add(t)) continue;
                    int s = resolved[t & 0xFF];
                    report.UnknownTypes.Add(new BSII_UnknownType { Type = t, Unit = def.Name, Field = def.Names[i], ReadAs = s == 0 ? null : Describe(s) });
                }
            report.UnknownTypes.Sort((a, b) => a.Type.CompareTo(b.Type));
            return report;
        }

        bool partial;

        void ReadPass(out int skipped, out int spans)
        {
            int o = 8;
            skipped = spans = 0;
            while (o < b.Length)
            {
                int start = o;
                var r = ReadBlock(o);
                if (r.End >= 0)
                {
                    if (r.Block != null)
                        Blocks.Add(r.Block);
                    else if (r.NewDef != null && confirmed.Add(r.NewDef.Id))
                        defs[r.NewDef.Id] = r.NewDef;
                    o = r.End;
                    continue;
                }
                if (r.End == Unknown && TryInfer(start, out o))
                    continue;
                o = Resync(start);
                skipped += o - start;
                spans++;
            }
        }

        const int Bad = -1, Unknown = -2;

        struct BlockRead
        {
            public int End;
            public BSII_LaidOutBlock Block;
            public BSII_StructDef NewDef;
        }

        BlockRead ReadBlock(int o)
        {
            var bad = new BlockRead { End = Bad };
            if (o > b.Length - 4) return bad;
            uint bt = BitConverter.ToUInt32(b, o);
            if (bt == 0)
            {
                int e = ReadDef(b, o + 4, out var def);
                return e < 0 ? bad : new BlockRead { End = e, NewDef = def };
            }
            if (!defs.TryGetValue(bt, out var sd)) return bad;
            int p = MeasureId(b, o + 4);
            if (p < 0) return bad;
            var offsets = new int[sd.Types.Length];
            for (int i = 0; i < sd.Types.Length; i++)
            {
                int s = resolved[sd.Types[i] & 0xFF];
                if (s == 0) return new BlockRead { End = Unknown };
                offsets[i] = p;
                p = Measure(b, p, s, sd.Types[i]);
                if (p < 0) return bad;
            }
            return new BlockRead { End = p, Block = new BSII_LaidOutBlock { Def = sd, Start = o, Offsets = offsets } };
        }

        bool TryInfer(int start, out int end)
        {
            end = Bad;
            var readings = new List<Reading>();
            try
            {
                foreach (var h in alts)
                    readings.AddRange(Walk(start, h, true) ?? Enumerable.Empty<Reading>());
            }
            catch (TooManyReadings)
            {
                return false;
            }
            var ends = readings.Select(r => r.End).Distinct().ToList();
            foreach (int k in new[] { ChainBlocks, 4 * ChainBlocks, 16 * ChainBlocks })
            {
                if (ends.Count <= 1) break;
                var verdicts = ends.Select(e => Chain(e, readings.Where(r => r.End == e).Select(r => r.H), k)).ToList();
                if (verdicts.Any(v => v == null)) return false;
                ends = ends.Where((e, i) => verdicts[i] == true).ToList();
            }
            if (ends.Count != 1) return false;

            end = ends[0];
            int e0 = end;
            var keep = readings.Where(r => r.End == e0).ToList();
            var def = defs[BitConverter.ToUInt32(b, start)];
            var agreed = new int[def.Types.Length];
            for (int i = 0; i < agreed.Length; i++)
                agreed[i] = keep.All(r => r.Offsets[i] == keep[0].Offsets[i]) ? keep[0].Offsets[i] : Bad;
            partial |= agreed.Contains(Bad);

            alts = keep.Select(r => r.H).Distinct().ToList();
            foreach (uint f in alts.SelectMany(a => a.Families).Distinct().ToList())
            {
                var masks = alts.Select(a => a.Get(f)).Distinct().ToList();
                if (masks.Count != 1 || (masks[0] & (masks[0] - 1)) != 0) continue;
                shapes[f] = Scalars[Log2(masks[0])];
                alts = alts.Select(a => a.Without(f)).Distinct().ToList();
                for (int i = 0; i < def.Types.Length; i++)
                    if (Family(def.Types[i]) == f)
                        Notes.Add($"BSII: type 0x{def.Types[i]:X2} in {def.Name}.{def.Names[i]} read as {Describe(ShapeFor(def.Types[i], shapes[f]))}");
            }
            Resolve();
            Blocks.Add(new BSII_LaidOutBlock { Def = def, Start = start, Offsets = agreed });
            return true;
        }

        int Resync(int start)
        {
            for (int c = start + 1; c < b.Length - 4; c++)
            {
                uint bt = BitConverter.ToUInt32(b, c);
                if (bt != 0 && !defs.ContainsKey(bt)) continue;
                var landing = ReadBlock(c);
                if ((landing.Block != null || landing.NewDef != null) && Lands(landing.End))
                    return landing.End;
            }
            return b.Length;
        }

        bool Lands(int o)
        {
            var frontier = new Dictionary<(int, Hyp), int> { [(o, Hyp.Empty)] = 1 };
            for (int step = 0; step < 16 * ChainBlocks; step++)
            {
                var next = new Dictionary<(int, Hyp), int>();
                foreach (var state in frontier)
                {
                    var (off, h) = state.Key;
                    int read = state.Value;
                    if (read > 4 * ChainBlocks || (off == b.Length && !h.Families.Any())) return true;
                    var r = ReadBlock(off);
                    if (r.End >= 0)
                    {
                        Keep(next, (r.End, h), read + (r.Block != null || r.NewDef != null ? 1 : 0));
                        continue;
                    }
                    if (r.End != Unknown) continue;
                    try
                    {
                        foreach (var x in Walk(off, h, false) ?? Enumerable.Empty<Reading>())
                            Keep(next, (x.End, x.H), read);
                    }
                    catch (TooManyReadings)
                    {
                        return false;
                    }
                }
                if (next.Count == 0 || next.Count > MaxReadings) return false;
                frontier = next;
            }
            return false;
        }

        static void Keep(Dictionary<(int, Hyp), int> states, (int, Hyp) key, int read)
        {
            if (!states.TryGetValue(key, out int had) || had < read)
                states[key] = read;
        }

        bool? Chain(int o, IEnumerable<Hyp> start, int blocks)
        {
            var frontier = new HashSet<(int, Hyp)>(start.Select(h => (o, h)));
            for (int step = 0; step < blocks; step++)
            {
                var next = new HashSet<(int, Hyp)>();
                foreach (var (off, h) in frontier)
                {
                    if (off == b.Length) return true;
                    List<Reading> rs;
                    try
                    {
                        rs = Walk(off, h, false);
                    }
                    catch (TooManyReadings)
                    {
                        return null;
                    }
                    if (rs != null)
                        foreach (var r in rs) next.Add((r.End, r.H));
                }
                if (next.Count == 0) return false;
                if (next.Count > MaxReadings) return null;
                frontier = next;
            }
            return true;
        }

        class TooManyReadings : Exception { }

        class Reading
        {
            public int End;
            public Hyp H;
            public int[] Offsets;
        }

        class Path
        {
            public int Offset;
            public Hyp H;
            public Path Prev;
        }

        List<Reading> Walk(int o, Hyp h, bool withOffsets)
        {
            if (o > b.Length - 4) return null;
            uint bt = BitConverter.ToUInt32(b, o);
            if (bt == 0)
            {
                int e = ReadDef(b, o + 4, out _);
                return e < 0 ? null : new List<Reading> { new Reading { End = e, H = h } };
            }
            if (!defs.TryGetValue(bt, out var sd)) return null;
            int idEnd = MeasureId(b, o + 4);
            if (idEnd < 0) return null;
            var paths = new List<Path> { new Path { Offset = idEnd, H = h } };
            foreach (uint t in sd.Types)
            {
                var next = new Dictionary<(int, Hyp), Path>();
                int s = resolved[t & 0xFF];
                foreach (var p in paths)
                {
                    if (s != 0)
                    {
                        Add(next, Measure(b, p.Offset, s, t), p.H, p);
                        continue;
                    }
                    uint f = Family(t);
                    int mask = p.H.Get(f);
                    var groups = new List<KeyValuePair<int, int>>();
                    for (int c = 0; c < Scalars.Length; c++)
                    {
                        if ((mask & (1 << c)) == 0) continue;
                        int e = Measure(b, p.Offset, ShapeFor(t, Scalars[c]), t);
                        if (e < 0) continue;
                        int g = groups.FindIndex(x => x.Key == e);
                        if (g < 0) groups.Add(new KeyValuePair<int, int>(e, 1 << c));
                        else groups[g] = new KeyValuePair<int, int>(e, groups[g].Value | (1 << c));
                    }
                    foreach (var g in groups)
                        Add(next, g.Key, p.H.With(f, g.Value), p);
                }
                if (next.Count == 0) return null;
                if (next.Count > MaxReadings) throw new TooManyReadings();
                paths = next.Values.ToList();
            }
            return paths.Select(p => new Reading { End = p.Offset, H = p.H, Offsets = withOffsets ? Offsets(p, sd.Types.Length) : null }).ToList();
        }

        static void Add(Dictionary<(int, Hyp), Path> next, int end, Hyp h, Path from)
        {
            if (end >= 0 && !next.ContainsKey((end, h)))
                next[(end, h)] = new Path { Offset = end, H = h, Prev = from };
        }

        static int[] Offsets(Path p, int count)
        {
            var offsets = new int[count];
            for (int i = count - 1; i >= 0; i--)
            {
                p = p.Prev;
                offsets[i] = p.Offset;
            }
            return offsets;
        }

        void Resolve()
        {
            for (uint t = 0; t < 256; t++)
            {
                if (shapes.TryGetValue(t, out int s)) resolved[t] = s;
                else if ((t & 1) == 0 && t > 0 && shapes.TryGetValue(t - 1, out s) && s < Array) resolved[t] = Array + s;
                else resolved[t] = 0;
            }
        }

        static uint Family(uint t) => (t - 1) | 1;

        static int ShapeFor(uint t, int scalar) => (t & 1) != 0 ? scalar : Array + scalar;

        static int Log2(int bit)
        {
            int i = 0;
            while ((bit >>= 1) != 0) i++;
            return i;
        }

        static string Describe(int shape) =>
            shape >= Array ? "array of " + Describe(shape - Array) : shape == Str ? "string" : shape == Id ? "id" : shape + " bytes";

        static bool IsBool(uint t) => t == 0x35 || t == 0x36;

        static bool IsToken(uint t) => t == 0x03 || t == 0x04;

        static int Measure(byte[] b, int o, int shape, uint t)
        {
            if (o < 0) return Bad;
            if (shape >= Array)
            {
                if (o > b.Length - 4) return Bad;
                long n = BitConverter.ToUInt32(b, o);
                o += 4;
                int inner = shape - Array;
                if (inner < Str)
                {
                    if (n * inner > b.Length - o) return Bad;
                    if (IsBool(t) || IsToken(t))
                        for (int i = 0; i < n; i++)
                            if (Measure(b, o + i * inner, inner, t) < 0) return Bad;
                    return o + (int)(n * inner);
                }
                if (n > b.Length - o) return Bad;
                for (long i = 0; i < n && o >= 0; i++)
                    o = Measure(b, o, inner, t);
                return o;
            }
            if (shape == Str) return MeasureString(b, o, t != 0x01 && t != 0x02);
            if (shape == Id) return MeasureId(b, o);
            if (o > b.Length - shape) return Bad;
            if (IsBool(t) && b[o] > 1) return Bad;
            if (IsToken(t) && !TokenOk(BitConverter.ToUInt64(b, o))) return Bad;
            return o + shape;
        }

        static int MeasureString(byte[] b, int o, bool checkUtf8)
        {
            if (o > b.Length - 4) return Bad;
            long n = BitConverter.ToUInt32(b, o);
            o += 4;
            if (n > b.Length - o) return Bad;
            if (checkUtf8 && !Utf8Ok(b, o, (int)n)) return Bad;
            return o + (int)n;
        }

        static int MeasureId(byte[] b, int o)
        {
            if (o >= b.Length) return Bad;
            int parts = b[o++];
            if (parts == 0xFF) return o <= b.Length - 8 ? o + 8 : Bad;
            if (parts > 12 || parts * 8 > b.Length - o) return Bad;
            for (int i = 0; i < parts; i++)
                if (!TokenOk(BitConverter.ToUInt64(b, o + 8 * i))) return Bad;
            return o + 8 * parts;
        }

        static bool TokenOk(ulong v)
        {
            for (; v != 0; v /= 38)
                if (v % 38 == 0) return false;
            return true;
        }

        static bool Utf8Ok(byte[] b, int o, int n)
        {
            int end = o + n;
            while (o < end)
            {
                int c = b[o++];
                if (c < 0x80) continue;
                int extra = c >= 0xC2 && c <= 0xDF ? 1 : c >= 0xE0 && c <= 0xEF ? 2 : c >= 0xF0 && c <= 0xF4 ? 3 : 0;
                if (extra == 0 || end - o < extra) return false;
                int c1 = b[o];
                if ((c == 0xE0 && c1 < 0xA0) || (c == 0xED && c1 > 0x9F) || (c == 0xF0 && c1 < 0x90) || (c == 0xF4 && c1 > 0x8F))
                    return false;
                for (int i = 0; i < extra; i++)
                    if ((b[o + i] & 0xC0) != 0x80) return false;
                o += extra;
            }
            return true;
        }

        static int ReadName(byte[] b, int o, out string name)
        {
            name = null;
            if (o > b.Length - 4) return Bad;
            long n = BitConverter.ToUInt32(b, o);
            o += 4;
            if (n == 0 || n > 255 || n > b.Length - o) return Bad;
            for (int i = 0; i < n; i++)
                if (b[o + i] < 0x21 || b[o + i] > 0x7E) return Bad;
            name = System.Text.Encoding.ASCII.GetString(b, o, (int)n);
            return o + (int)n;
        }

        static int ReadDef(byte[] b, int o, out BSII_StructDef def)
        {
            def = null;
            if (o >= b.Length) return Bad;
            int validity = b[o++];
            if (validity == 0) return o;
            if (validity != 1 || o > b.Length - 4) return Bad;
            uint id = BitConverter.ToUInt32(b, o);
            o = ReadName(b, o + 4, out string name);
            var types = new List<uint>();
            var names = new List<string>();
            var ordinals = new List<Dictionary<uint, string>>();
            while (o >= 0)
            {
                if (o > b.Length - 4) return Bad;
                uint t = BitConverter.ToUInt32(b, o);
                o += 4;
                if (t == 0) break;
                if (t > 0xFF) return Bad;
                o = ReadName(b, o, out string field);
                Dictionary<uint, string> list = null;
                if (t == (uint)DataTypeIdFormat.OrdinalString && o >= 0)
                    o = ReadOrdinals(b, o, out list);
                types.Add(t);
                names.Add(field);
                ordinals.Add(list);
            }
            if (o < 0) return Bad;
            def = new BSII_StructDef { Id = id, Name = name, Types = types.ToArray(), Names = names.ToArray(), Ordinals = ordinals.ToArray() };
            return o;
        }

        static int ReadOrdinals(byte[] b, int o, out Dictionary<uint, string> list)
        {
            list = new Dictionary<uint, string>();
            if (o > b.Length - 4) return Bad;
            uint n = BitConverter.ToUInt32(b, o);
            o += 4;
            if (n > 100000) return Bad;
            for (uint i = 0; i < n; i++)
            {
                if (o > b.Length - 4) return Bad;
                uint ordinal = BitConverter.ToUInt32(b, o);
                int start = o + 4;
                o = MeasureString(b, start, false);
                if (o < 0) return Bad;
                list[ordinal] = System.Text.Encoding.UTF8.GetString(b, start + 4, o - start - 4);
            }
            return o;
        }

        static Dictionary<uint, BSII_StructDef> Prescan(byte[] b)
        {
            var found = new Dictionary<uint, BSII_StructDef>();
            for (int i = 8; i <= b.Length - 5; i++)
            {
                if (b[i + 4] != 1 || b[i] != 0 || b[i + 1] != 0 || b[i + 2] != 0 || b[i + 3] != 0) continue;
                if (ReadDef(b, i + 4, out var def) >= 0 && def.Types.Length > 0 && !found.ContainsKey(def.Id))
                    found[def.Id] = def;
            }
            return found;
        }

        sealed class Hyp : IEquatable<Hyp>
        {
            public static readonly Hyp Empty = new Hyp(new uint[0], new int[0]);
            readonly uint[] families;
            readonly int[] masks;

            Hyp(uint[] families, int[] masks)
            {
                this.families = families;
                this.masks = masks;
            }

            public IEnumerable<uint> Families => families;

            public int Get(uint f)
            {
                int i = System.Array.BinarySearch(families, f);
                return i >= 0 ? masks[i] : AllScalars;
            }

            public Hyp With(uint f, int mask)
            {
                int i = System.Array.BinarySearch(families, f);
                if (i >= 0)
                {
                    var m = (int[])masks.Clone();
                    m[i] = mask;
                    return new Hyp(families, m);
                }
                i = ~i;
                var fs = new uint[families.Length + 1];
                var ms = new int[masks.Length + 1];
                System.Array.Copy(families, fs, i);
                System.Array.Copy(masks, ms, i);
                fs[i] = f;
                ms[i] = mask;
                System.Array.Copy(families, i, fs, i + 1, families.Length - i);
                System.Array.Copy(masks, i, ms, i + 1, masks.Length - i);
                return new Hyp(fs, ms);
            }

            public Hyp Without(uint f)
            {
                int i = System.Array.BinarySearch(families, f);
                if (i < 0) return this;
                return new Hyp(families.Where((x, j) => j != i).ToArray(), masks.Where((x, j) => j != i).ToArray());
            }

            public bool Equals(Hyp other) =>
                other != null && families.SequenceEqual(other.families) && masks.SequenceEqual(other.masks);

            public override bool Equals(object obj) => Equals(obj as Hyp);

            public override int GetHashCode()
            {
                int h = 17;
                for (int i = 0; i < families.Length; i++)
                    h = h * 31 + (int)families[i] * 65599 + masks[i];
                return h;
            }
        }
    }
}
