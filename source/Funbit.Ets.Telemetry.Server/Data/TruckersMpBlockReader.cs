using System;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Funbit.Ets.Telemetry.Server.Data
{
    public class TruckersMpBlockReader : IDisposable
    {
        public const string MapName = "Local\\TSGPSTruckersMP";
        public const int MapSize = 48 * 1024;
        public const int HeaderSize = 56;
        public const int PlayerSize = 180;
        const int MaxPlayers = 256;
        const int ReadAttempts = 5;

        const int SequenceOffset = 0;
        const int VersionOffset = 4;
        const int TickOffset = 8;
        const int ServerIdOffset = 16;
        const int AccountIdOffset = 24;
        const int CompanyIdOffset = 32;
        const int ConnectedOffset = 40;
        const int FaultedOffset = 44;
        const int PlayerCountOffset = 48;

        static readonly Lazy<TruckersMpBlockReader> _instance = new Lazy<TruckersMpBlockReader>(() => new TruckersMpBlockReader(MapName));
        public static TruckersMpBlockReader Instance => _instance.Value;

        static readonly log4net.ILog Log = log4net.LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        readonly MemoryMappedFile _map;
        readonly MemoryMappedViewAccessor _view;

        [DllImport("kernel32.dll")]
        static extern ulong GetTickCount64();

        public TruckersMpBlockReader(string mapName)
        {
            try
            {
                _map = MemoryMappedFile.CreateOrOpen(mapName, MapSize, MemoryMappedFileAccess.ReadWrite);
                _view = _map.CreateViewAccessor(0, MapSize);
            }
            catch (Exception e)
            {
                Log.Warn("TruckersMP block unavailable", e);
            }
        }

        /// <summary>The caller's clock (8 bytes), then the block's header and players.</summary>
        public byte[] ReadRaw()
        {
            byte[] block = ReadStable();
            var result = new byte[8 + block.Length];
            BitConverter.GetBytes(GetTickCount64()).CopyTo(result, 0);
            block.CopyTo(result, 8);
            return result;
        }

        public TruckersMpV1 ReadHeader()
        {
            if (_view == null || _view.ReadUInt32(VersionOffset) == 0)
                return null;
            return new TruckersMpV1
            {
                AgeMs = (long)(GetTickCount64() - _view.ReadUInt64(TickOffset)),
                Connected = _view.ReadUInt32(ConnectedOffset) != 0,
                Faulted = _view.ReadUInt32(FaultedOffset) != 0,
                ServerId = _view.ReadUInt64(ServerIdOffset),
                AccountId = _view.ReadUInt64(AccountIdOffset),
                CompanyId = _view.ReadUInt64(CompanyIdOffset),
            };
        }

        byte[] ReadStable()
        {
            byte[] block = new byte[HeaderSize];
            if (_view == null)
                return block;
            for (int attempt = 0; attempt < ReadAttempts; attempt++)
            {
                int before = _view.ReadInt32(SequenceOffset);
                if ((before & 1) != 0)
                    continue;
                uint count = Math.Min(_view.ReadUInt32(PlayerCountOffset), MaxPlayers);
                block = new byte[HeaderSize + count * PlayerSize];
                _view.ReadArray(0, block, 0, block.Length);
                if (_view.ReadInt32(SequenceOffset) == before)
                    return block;
            }
            return new byte[HeaderSize];
        }

        public void Dispose()
        {
            _view?.Dispose();
            _map?.Dispose();
        }
    }
}
