using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SIIDecryptSharp;

namespace PairingTests
{
    static partial class Program
    {
        static void BsiiDecoding()
        {
            string control = DecodeBsii(Assemble(BsiiBlocks(false)));
            Check(control.Split('\n').Count(l => l.TrimEnd().EndsWith(" {")) == 40, "control file decodes every unit");
            Check(DecodeBsii(Assemble(BsiiBlocks(true))) == control, "fields of a type the decoder lacks are skipped and every other value is read");

            var report = DecodeReport(Assemble(BsiiBlocks(true)));
            var extra = report.UnknownTypes.FirstOrDefault(u => u.Type == 0x45);
            var extras = report.UnknownTypes.FirstOrDefault(u => u.Type == 0x46);
            Check(report.UnknownTypes.Count == 2 && extra?.Unit == "item" && extra.Field == "extra" && extra.ReadAs == "12 bytes"
                  && extras?.Unit == "item" && extras.Field == "extras" && extras.ReadAs == "array of 12 bytes" && report.SkippedSpans == 0,
                "report: each unknown type with the first unit and field it is in, and the shape it was read as");
            Check(DecodeReport(Assemble(BsiiBlocks(false))).Clean, "report of a file with known types only is clean");

            var blocks = BsiiBlocks(false);
            var damaged = new List<byte[]>(blocks);
            damaged[12] = Enumerable.Range(0, 23).Select(i => (byte)(i * 37 + 11)).ToArray();
            blocks.RemoveRange(12, 2);
            Check(DecodeBsii(Assemble(damaged)) == DecodeBsii(Assemble(blocks)), "a damaged unit and the one it resumes on are dropped, the units after them are read");
            report = DecodeReport(Assemble(damaged));
            Check(report.SkippedSpans == 1 && report.SkippedBytes > 23 && !report.Clean, "report: one skipped span of " + report.SkippedBytes + " bytes");

            damaged = BsiiBlocks(true);
            damaged[2] = damaged[2].Take(9).ToArray();
            blocks = BsiiBlocks(false);
            blocks.RemoveRange(2, 2);
            Check(DecodeBsii(Assemble(damaged)) == DecodeBsii(Assemble(blocks)), "a damaged unit before the first readable unit of a type the decoder lacks");

            blocks = BsiiBlocks(false);
            damaged = new List<byte[]>(blocks);
            damaged[blocks.Count - 3] = new byte[] { 9, 9, 9, 9, 9, 9, 9 };
            blocks.RemoveRange(blocks.Count - 3, 2);
            Check(DecodeBsii(Assemble(damaged)) == DecodeBsii(Assemble(blocks)), "a damaged unit near the end of the file");

            var whole = Assemble(BsiiBlocks(true));
            var rnd = new Random(3);
            int threw = 0;
            for (int cut = 8; cut < whole.Length; cut += 5)
                threw += DecodeThrows(whole.Take(cut).ToArray());
            for (int i = 0; i < 300; i++)
            {
                var flipped = (byte[])whole.Clone();
                flipped[8 + rnd.Next(flipped.Length - 8)] ^= (byte)(1 << rnd.Next(8));
                threw += DecodeThrows(flipped);
            }
            Check(threw == 0, "cut or flipped files never throw: " + threw);

            var w = new BsiiWriter();
            w.U32(0).Raw(new byte[] { 1 }).U32(3).Str("choice").U32(0x37).Str("a").U32(2).U32(0).Str("x").U32(1).Str("y")
                .U32(0x37).Str("b").U32(2).U32(0).Str("p").U32(1).Str("q").U32(0);
            w.Unit(3, "c1").U32(1).U32(0);
            string choice = DecodeBsii(Assemble(new List<byte[]> { w.ToArray() }));
            Check(choice.Contains(" a: y") && choice.Contains(" b: p"), "each ordinal field uses its own list: " + choice.Replace("\n", " "));

            w = new BsiiWriter();
            w.Def(1, "size_data", (0x41, "size"), (0x27, "n"));
            w.Unit(1, "s1").U32(256).U32(128).U32(5);
            string text = DecodeBsii(Assemble(new List<byte[]> { w.ToArray() }));
            Check(text.Contains(" size: (256, 128)") && text.Contains(" n: 5"), "two-int vector: " + text.Replace("\n", " "));
        }

        static string DecodeBsii(byte[] bytes) => Encoding.UTF8.GetString(BSII_Decoder.Decode(ref bytes));

        static BSII_DecodeReport DecodeReport(byte[] bytes)
        {
            BSII_Decoder.Decode(ref bytes, out var report);
            return report;
        }

        static int DecodeThrows(byte[] bytes)
        {
            try
            {
                DecodeBsii(bytes);
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("  " + ex.GetType().Name + " at length " + bytes.Length);
                return 1;
            }
        }

        static byte[] Assemble(List<byte[]> blocks)
        {
            var s = new MemoryStream();
            s.Write(BitConverter.GetBytes(0x49495342u), 0, 4);
            s.Write(BitConverter.GetBytes(3u), 0, 4);
            foreach (var block in blocks) s.Write(block, 0, block.Length);
            return s.ToArray();
        }

        static List<byte[]> BsiiBlocks(bool withUnknownType)
        {
            var rnd = new Random(7);
            var blocks = new List<byte[]>();
            var item = new List<(uint, string)> { (0x01, "name") };
            if (withUnknownType) item.Add((0x45, "extra"));
            item.AddRange(new (uint, string)[] { (0x27, "count"), (0x03, "kind") });
            if (withUnknownType) item.Add((0x46, "extras"));
            item.Add((0x35, "flag"));
            blocks.Add(new BsiiWriter().Def(7, "item", item.ToArray()).ToArray());
            blocks.Add(new BsiiWriter().Def(9, "place", (0x09, "pos"), (0x04, "tags"), (0x39, "owner")).ToArray());
            for (int i = 0; i < 20; i++)
            {
                var extra = Bytes(rnd, 12);
                var extras = Enumerable.Range(0, rnd.Next(4)).Select(_ => Bytes(rnd, 12)).ToList();
                var w = new BsiiWriter().Unit(7, "item", "i" + i).Str(Word(rnd));
                if (withUnknownType) w.Raw(extra);
                w.U32((uint)rnd.Next()).U64(BsiiWriter.Token(Word(rnd)));
                if (withUnknownType)
                {
                    w.U32((uint)extras.Count);
                    foreach (var e in extras) w.Raw(e);
                }
                blocks.Add(w.Raw(new[] { (byte)rnd.Next(2) }).ToArray());

                w = new BsiiWriter().Unit(9, "place", "p" + i);
                for (int c = 0; c < 3; c++) w.Raw(BitConverter.GetBytes((float)rnd.Next(-5000, 5000)));
                int tags = rnd.Next(3);
                w.U32((uint)tags);
                for (int t = 0; t < tags; t++) w.U64(BsiiWriter.Token(Word(rnd)));
                blocks.Add(w.Raw(new byte[] { 2 }).U64(BsiiWriter.Token("company")).U64(BsiiWriter.Token(Word(rnd))).ToArray());
            }
            return blocks;
        }

        static byte[] Bytes(Random rnd, int n)
        {
            var b = new byte[n];
            rnd.NextBytes(b);
            return b;
        }

        static string Word(Random rnd) =>
            new string(Enumerable.Range(0, rnd.Next(3, 10)).Select(_ => (char)('a' + rnd.Next(26))).ToArray());

        class BsiiWriter
        {
            readonly MemoryStream s = new MemoryStream();

            public static ulong Token(string t)
            {
                ulong v = 0;
                for (int i = t.Length - 1; i >= 0; i--)
                    v = v * 38 + (ulong)"0123456789abcdefghijklmnopqrstuvwxyz_".IndexOf(t[i]) + 1;
                return v;
            }

            public BsiiWriter Raw(byte[] b)
            {
                s.Write(b, 0, b.Length);
                return this;
            }

            public BsiiWriter U32(uint v) => Raw(BitConverter.GetBytes(v));

            public BsiiWriter U64(ulong v) => Raw(BitConverter.GetBytes(v));

            public BsiiWriter Str(string v)
            {
                var b = Encoding.UTF8.GetBytes(v);
                return U32((uint)b.Length).Raw(b);
            }

            public BsiiWriter Def(uint id, string name, params (uint type, string field)[] fields)
            {
                U32(0).Raw(new byte[] { 1 }).U32(id).Str(name);
                foreach (var f in fields) U32(f.type).Str(f.field);
                return U32(0);
            }

            public BsiiWriter Unit(uint id, params string[] parts)
            {
                U32(id).Raw(new[] { (byte)parts.Length });
                foreach (var p in parts) U64(Token(p));
                return this;
            }

            public byte[] ToArray() => s.ToArray();
        }
    }
}
