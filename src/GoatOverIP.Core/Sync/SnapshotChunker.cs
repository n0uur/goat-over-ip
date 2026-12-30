using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace GoatOverIP.Core.Sync
{
    public sealed class SnapshotChunk
    {
        public int TransferId;
        public int ChunkIndex;
        public byte[] Data;
    }

    public sealed class SnapshotSplitResult
    {
        public int TransferId;
        public int CompressedLength;
        public int UncompressedLength;
        public uint Crc32;
        public List<SnapshotChunk> Chunks;
    }

    public static class SnapshotChunker
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        public static byte[] Compress(byte[] raw)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (GZipStream gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                {
                    gz.Write(raw, 0, raw.Length);
                }
                return ms.ToArray();
            }
        }

        public static byte[] Decompress(byte[] compressed)
        {
            using (MemoryStream input = new MemoryStream(compressed))
            using (GZipStream gz = new GZipStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream())
            {
                gz.CopyTo(output);
                return output.ToArray();
            }
        }

        public static SnapshotSplitResult Split(int transferId, byte[] rawBytes, int chunkSize = 32768)
        {
            if (rawBytes == null)
            {
                throw new ArgumentNullException(nameof(rawBytes));
            }
            if (chunkSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkSize));
            }

            byte[] compressed = Compress(rawBytes);
            uint crc = ComputeCrc32(compressed);
            int totalChunks = Math.Max(1, (compressed.Length + chunkSize - 1) / chunkSize);
            List<SnapshotChunk> chunks = new List<SnapshotChunk>(totalChunks);

            for (int i = 0; i < totalChunks; i++)
            {
                int offset = i * chunkSize;
                int len = Math.Min(chunkSize, compressed.Length - offset);
                byte[] slice = new byte[len];
                if (len > 0)
                {
                    Buffer.BlockCopy(compressed, offset, slice, 0, len);
                }

                chunks.Add(new SnapshotChunk
                {
                    TransferId = transferId,
                    ChunkIndex = i,
                    Data = slice
                });
            }

            return new SnapshotSplitResult
            {
                TransferId = transferId,
                CompressedLength = compressed.Length,
                UncompressedLength = rawBytes.Length,
                Crc32 = crc,
                Chunks = chunks
            };
        }

        public static uint ComputeCrc32(byte[] data)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < data.Length; i++)
            {
                byte idx = (byte)((crc ^ data[i]) & 0xFFu);
                crc = (crc >> 8) ^ CrcTable[idx];
            }
            return ~crc;
        }

        private static uint[] BuildCrcTable()
        {
            uint[] table = new uint[256];
            const uint poly = 0xEDB88320u;
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int bit = 0; bit < 8; bit++)
                {
                    c = (c & 1u) != 0 ? (poly ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }
    }

    public sealed class SnapshotAssembler
    {
        private int _transferId = -1;
        private int _expectedCompressedLength;
        private int _totalChunks;
        private uint _expectedCrc;
        private byte[][] _chunks;
        private int _receivedCount;

        public int TransferId => _transferId;
        public int ReceivedChunks => _receivedCount;
        public int TotalChunks => _totalChunks;
        public bool IsActive => _transferId >= 0;

        public void Begin(int transferId, int compressedLength, int totalChunks, uint expectedCrc)
        {
            _transferId = transferId;
            _expectedCompressedLength = compressedLength;
            _totalChunks = Math.Max(1, totalChunks);
            _expectedCrc = expectedCrc;
            _chunks = new byte[_totalChunks][];
            _receivedCount = 0;
        }

        public bool AddChunk(int transferId, int chunkIndex, byte[] data, out byte[] rawDecompressed, out string error)
        {
            rawDecompressed = null;
            error = null;

            if (transferId != _transferId || _chunks == null)
            {
                error = $"Unexpected transferId {transferId} (active {_transferId})";
                return false;
            }

            if (chunkIndex < 0 || chunkIndex >= _totalChunks)
            {
                error = $"Chunk index {chunkIndex} out of range 0..{_totalChunks - 1}";
                return false;
            }

            if (_chunks[chunkIndex] == null)
            {
                _receivedCount++;
            }
            _chunks[chunkIndex] = data ?? Array.Empty<byte>();

            if (_receivedCount < _totalChunks)
            {
                return false;
            }

            byte[] compressed = new byte[_expectedCompressedLength];
            int offset = 0;
            for (int i = 0; i < _totalChunks; i++)
            {
                byte[] chunk = _chunks[i];
                if (offset + chunk.Length > compressed.Length)
                {
                    error = "Reassembled snapshot exceeded declared compressed length.";
                    Reset();
                    return false;
                }
                Buffer.BlockCopy(chunk, 0, compressed, offset, chunk.Length);
                offset += chunk.Length;
            }

            if (offset != _expectedCompressedLength)
            {
                error = $"Snapshot byte length mismatch: got {offset}, expected {_expectedCompressedLength}.";
                Reset();
                return false;
            }

            uint actualCrc = SnapshotChunker.ComputeCrc32(compressed);
            if (actualCrc != _expectedCrc)
            {
                error = $"Snapshot CRC32 mismatch: got 0x{actualCrc:X8}, expected 0x{_expectedCrc:X8}.";
                Reset();
                return false;
            }

            rawDecompressed = SnapshotChunker.Decompress(compressed);
            Reset();
            return true;
        }

        public void Reset()
        {
            _transferId = -1;
            _chunks = null;
            _receivedCount = 0;
            _totalChunks = 0;
            _expectedCompressedLength = 0;
            _expectedCrc = 0;
        }
    }
}
