using System;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using SCSSdkClient.Object;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public class BusJobBlockReader : IDisposable
    {
        public const string MapName = "Local\\TSGPSBusJob";
        public const int MapSize = 72 * 1024;
        public const int Capacity = 512;
        public const int ConfigOffset = 8;
        public const int AttributesOffset = ConfigOffset + 12 + TextSize;
        public const int AttributeSize = 8 + 2 * TextSize;
        const int TextSize = 64;
        const int ReadAttempts = 5;

        const int SequenceOffset = 0;
        const int VersionOffset = 4;

        static readonly Lazy<BusJobBlockReader> _instance = new Lazy<BusJobBlockReader>(() => new BusJobBlockReader(MapName));
        public static BusJobBlockReader Instance => _instance.Value;

        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        readonly MemoryMappedFile _map;
        readonly MemoryMappedViewAccessor _view;
        SCSTelemetry.GenericBlock _last;

        public BusJobBlockReader(string mapName)
        {
            try
            {
                _map = MemoryMappedFile.CreateOrOpen(mapName, MapSize, MemoryMappedFileAccess.ReadWrite);
                _view = _map.CreateViewAccessor(0, MapSize);
            }
            catch (Exception e)
            {
                Log.Warn("Bus job block unavailable", e);
            }
        }

        public SCSTelemetry.GenericBlock Read()
        {
            if (_view == null || _view.ReadUInt32(VersionOffset) == 0)
                return null;
            // The plugin restarts the sequence with every game session, so it only guards the copy.
            for (int attempt = 0; attempt < ReadAttempts; attempt++)
            {
                int before = _view.ReadInt32(SequenceOffset);
                if ((before & 1) != 0)
                {
                    Thread.Yield();
                    continue;
                }
                uint stored = Math.Min(_view.ReadUInt32(ConfigOffset + 8), Capacity);
                var bytes = new byte[AttributesOffset + stored * AttributeSize];
                _view.ReadArray(0, bytes, 0, bytes.Length);
                if (_view.ReadInt32(SequenceOffset) == before)
                    return _last = Parse(bytes, stored);
            }
            return _last;
        }

        static SCSTelemetry.GenericBlock Parse(byte[] bytes, uint stored)
        {
            var block = new SCSTelemetry.GenericBlock
            {
                Sequence = BitConverter.ToUInt32(bytes, ConfigOffset),
                Count = BitConverter.ToUInt32(bytes, ConfigOffset + 4),
                Id = Text(bytes, ConfigOffset + 12)
            };
            for (int i = 0; i < stored; i++)
            {
                int at = AttributesOffset + i * AttributeSize;
                block.Attributes.Add(new SCSTelemetry.GenericAttribute
                {
                    Index = BitConverter.ToUInt32(bytes, at),
                    Type = BitConverter.ToUInt32(bytes, at + 4),
                    Name = Text(bytes, at + 8),
                    Value = Text(bytes, at + 8 + TextSize)
                });
            }
            return block;
        }

        static string Text(byte[] bytes, int offset)
        {
            int end = Array.IndexOf(bytes, (byte)0, offset, TextSize);
            return Encoding.UTF8.GetString(bytes, offset, (end < 0 ? offset + TextSize : end) - offset);
        }

        public static BusJobV1 ToBusJob(SCSTelemetry.GenericBlock block, float? averageSatisfaction) => block == null ? null : new BusJobV1
        {
            Id = block.Id,
            Count = block.Count,
            AverageSatisfaction = averageSatisfaction,
            Attributes = block.Attributes.Select(a => new BusJobAttributeV1 { Index = a.Index, Name = a.Name, Value = a.Value }).ToList()
        };

        public void Dispose()
        {
            _view?.Dispose();
            _map?.Dispose();
        }
    }
}
