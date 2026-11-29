using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public class EventLogReader : IDisposable
    {
        public const string MapName = "Local\\TSGPSEvents";
        public const uint Version = 2;
        public const int Capacity = 512;
        public const int Attributes = 24;
        public const int HeaderSize = 32;
        public const int EntrySize = 72 + Attributes * (NameSize + ValueSize);
        public const int MapSize = HeaderSize + Capacity * EntrySize;
        public const int NameSize = 64;
        public const int ValueSize = 48;
        const int KindSize = 32;

        static readonly Lazy<EventLogReader> _instance = new Lazy<EventLogReader>(() => new EventLogReader(MapName));
        public static EventLogReader Instance => _instance.Value;

        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        readonly MemoryMappedFile _map;
        readonly MemoryMappedViewAccessor _view;

        public EventLogReader(string mapName)
        {
            try
            {
                _map = MemoryMappedFile.CreateOrOpen(mapName, MapSize, MemoryMappedFileAccess.ReadWrite);
                _view = _map.CreateViewAccessor(0, MapSize);
            }
            catch (Exception e)
            {
                Log.Warn("Event block unavailable", e);
            }
        }

        public EventsV1 Read(long seenSession, uint seenSeq)
        {
            if (_view == null || _view.ReadUInt32(0) != Version)
                return null;
            long session = _view.ReadInt64(16);
            uint last = _view.ReadUInt32(8);
            uint after = seenSession == session && seenSeq <= last ? seenSeq : 0;
            uint first = Math.Max(after + 1, last > Capacity ? last - Capacity + 1 : 1);
            var entries = new List<EventEntryV1>();
            for (uint seq = first; seq <= last; seq++)
            {
                var entry = ReadEntry(seq);
                if (entry != null)
                    entries.Add(entry);
            }
            return new EventsV1 { Session = session, Now = SaveWatcher.ToUnixMs(DateTime.UtcNow), Entries = entries };
        }

        EventEntryV1 ReadEntry(uint seq)
        {
            long at = HeaderSize + (long)((seq - 1) % Capacity) * EntrySize;
            var bytes = new byte[EntrySize];
            _view.ReadArray(at, bytes, 0, EntrySize);
            if (BitConverter.ToUInt32(bytes, 0) != seq || _view.ReadUInt32(at) != seq)
                return null;
            uint count = Math.Min(BitConverter.ToUInt32(bytes, 4), Attributes);
            var attributes = new JObject();
            for (int i = 0; i < count; i++)
            {
                int offset = 72 + i * (NameSize + ValueSize);
                attributes[Text(bytes, offset, NameSize)] = Text(bytes, offset + NameSize, ValueSize);
            }
            return new EventEntryV1
            {
                Seq = seq,
                Kind = Text(bytes, 40, KindSize),
                Utc = BitConverter.ToInt64(bytes, 8),
                GameTime = BitConverter.ToUInt32(bytes, 16),
                X = BitConverter.ToDouble(bytes, 24),
                Z = BitConverter.ToDouble(bytes, 32),
                Attributes = attributes
            };
        }

        static string Text(byte[] bytes, int offset, int size)
        {
            int end = Array.IndexOf(bytes, (byte)0, offset, size);
            return Encoding.UTF8.GetString(bytes, offset, (end < 0 ? offset + size : end) - offset);
        }

        public void Dispose()
        {
            _view?.Dispose();
            _map?.Dispose();
        }
    }
}
