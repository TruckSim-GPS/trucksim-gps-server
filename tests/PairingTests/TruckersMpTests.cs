using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text.RegularExpressions;
using Funbit.Ets.Telemetry.Server.Data;

namespace PairingTests
{
    static partial class Program
    {
        static void TruckersMpBlock()
        {
            string name = "Local\\TSGPSTruckersMPTest" + Guid.NewGuid().ToString("N");
            using (var reader = new TruckersMpBlockReader(name))
            using (var map = MemoryMappedFile.OpenExisting(name))
            using (var view = map.CreateViewAccessor(0, TruckersMpBlockReader.MapSize))
            {
                Check(reader.ReadHeader() == null, "a block never written has no header");
                Check(reader.ReadRaw().Length == 8 + TruckersMpBlockReader.HeaderSize, "and its raw answer is the clock plus an empty header");

                view.Write(4, 1u);
                view.Write(8, (ulong)Environment.TickCount);
                view.Write(16, 4UL);
                view.Write(24, 6160086UL);
                view.Write(32, 77UL);
                view.Write(40, 1u);
                view.Write(48, 2u);
                view.Write(TruckersMpBlockReader.HeaderSize, 123456UL);
                view.Write(TruckersMpBlockReader.HeaderSize + TruckersMpBlockReader.PlayerSize, 654321UL);
                view.Write(0, 2);

                var header = reader.ReadHeader();
                Check(header.Connected && !header.Faulted && header.ServerId == 4 && header.AccountId == 6160086 && header.CompanyId == 77, "the header reads the identity fields");

                byte[] raw = reader.ReadRaw();
                Check(raw.Length == 8 + TruckersMpBlockReader.HeaderSize + 2 * TruckersMpBlockReader.PlayerSize, "raw answer: the clock, the header, each player");
                Check(BitConverter.ToUInt64(raw, 8 + TruckersMpBlockReader.HeaderSize) == 123456UL
                      && BitConverter.ToUInt64(raw, 8 + TruckersMpBlockReader.HeaderSize + TruckersMpBlockReader.PlayerSize) == 654321UL, "players pass through unchanged");

                view.Write(0, 3);
                Check(reader.ReadRaw().Length == 8 + TruckersMpBlockReader.HeaderSize, "a block being written answers no players");

                view.Write(0, 4);
                view.Write(48, 100000u);
                Check(reader.ReadRaw().Length == 8 + TruckersMpBlockReader.HeaderSize + 256 * TruckersMpBlockReader.PlayerSize, "a bad count stays inside the block");
            }

            string header2 = null;
            for (var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory); dir != null && header2 == null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "trucksim-gps-plugin", "scs-telemetry", "inc", "scs_truckersmp.hpp");
                if (File.Exists(path))
                    header2 = path;
            }
            if (header2 == null)
            {
                Console.WriteLine("  [skip] no trucksim-gps-plugin checkout next to this repo");
                return;
            }
            string text = File.ReadAllText(header2);
            Check(text.Contains(TruckersMpBlockReader.MapName.Replace("\\", "\\\\"))
                  && Regex.IsMatch(text, $@"sizeof\(tmpPlayer_t\) == {TruckersMpBlockReader.PlayerSize}\b")
                  && Regex.IsMatch(text, @"#define\s+TMP_BLOCK_SIZE\s+\(48 \* 1024\)"), "the plugin header: the same name, player size and block size");
        }
    }
}
