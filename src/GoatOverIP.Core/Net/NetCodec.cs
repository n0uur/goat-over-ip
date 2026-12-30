using System;
using System.IO;
using System.Text;

namespace GoatOverIP.Core.Net
{
    public sealed class NetWriter
    {
        private readonly MemoryStream _stream;
        private readonly BinaryWriter _writer;

        public NetWriter(int initialCapacity = 256)
        {
            _stream = new MemoryStream(initialCapacity);
            _writer = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);
        }

        public NetWriter(PacketType type, int initialCapacity = 256) : this(initialCapacity)
        {
            WriteByte((byte)type);
        }

        public int Length => (int)_stream.Length;

        public void WriteByte(byte value) => _writer.Write(value);
        public void WriteBool(bool value) => _writer.Write(value);
        public void WriteInt16(short value) => _writer.Write(value);
        public void WriteUInt16(ushort value) => _writer.Write(value);
        public void WriteInt32(int value) => _writer.Write(value);
        public void WriteUInt32(uint value) => _writer.Write(value);
        public void WriteInt64(long value) => _writer.Write(value);
        public void WriteSingle(float value) => _writer.Write(value);
        public void WriteDouble(double value) => _writer.Write(value);

        public void WriteString(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                _writer.Write(0);
                return;
            }

            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            _writer.Write(utf8.Length);
            _writer.Write(utf8);
        }

        public void WriteBytes(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                _writer.Write(0);
                return;
            }

            _writer.Write(data.Length);
            _writer.Write(data, 0, data.Length);
        }

        public void WriteBytes(byte[] data, int offset, int count)
        {
            if (data == null || count <= 0)
            {
                _writer.Write(0);
                return;
            }

            _writer.Write(count);
            _writer.Write(data, offset, count);
        }

        public byte[] ToArray()
        {
            _writer.Flush();
            return _stream.ToArray();
        }
    }

    public sealed class NetReader
    {
        private readonly byte[] _buffer;
        private readonly int _length;
        private int _offset;

        public NetReader(byte[] buffer, int length)
        {
            _buffer = buffer ?? throw new ArgumentNullException(nameof(buffer));
            _length = Math.Min(length, buffer.Length);
            _offset = 0;
        }

        public NetReader(byte[] buffer) : this(buffer, buffer?.Length ?? 0) { }

        public int Remaining => _length - _offset;
        public bool HasMore => _offset < _length;

        private void Ensure(int count)
        {
            if (_offset + count > _length)
            {
                throw new EndOfStreamException($"Packet truncated: needed {count} bytes, only {Remaining} remaining.");
            }
        }

        public PacketType ReadPacketType() => (PacketType)ReadByte();

        public byte ReadByte()
        {
            Ensure(1);
            return _buffer[_offset++];
        }

        public bool ReadBool() => ReadByte() != 0;

        public short ReadInt16()
        {
            Ensure(2);
            short v = BitConverter.ToInt16(_buffer, _offset);
            _offset += 2;
            return v;
        }

        public ushort ReadUInt16()
        {
            Ensure(2);
            ushort v = BitConverter.ToUInt16(_buffer, _offset);
            _offset += 2;
            return v;
        }

        public int ReadInt32()
        {
            Ensure(4);
            int v = BitConverter.ToInt32(_buffer, _offset);
            _offset += 4;
            return v;
        }

        public uint ReadUInt32()
        {
            Ensure(4);
            uint v = BitConverter.ToUInt32(_buffer, _offset);
            _offset += 4;
            return v;
        }

        public long ReadInt64()
        {
            Ensure(8);
            long v = BitConverter.ToInt64(_buffer, _offset);
            _offset += 8;
            return v;
        }

        public float ReadSingle()
        {
            Ensure(4);
            float v = BitConverter.ToSingle(_buffer, _offset);
            _offset += 4;
            return v;
        }

        public double ReadDouble()
        {
            Ensure(8);
            double v = BitConverter.ToDouble(_buffer, _offset);
            _offset += 8;
            return v;
        }

        public string ReadString()
        {
            int len = ReadInt32();
            if (len < 0)
            {
                throw new InvalidDataException($"Invalid string length: {len}");
            }
            if (len == 0)
            {
                return string.Empty;
            }
            Ensure(len);
            string s = Encoding.UTF8.GetString(_buffer, _offset, len);
            _offset += len;
            return s;
        }

        public byte[] ReadBytes()
        {
            int len = ReadInt32();
            if (len < 0)
            {
                throw new InvalidDataException($"Invalid byte array length: {len}");
            }
            if (len == 0)
            {
                return Array.Empty<byte>();
            }
            Ensure(len);
            byte[] result = new byte[len];
            Buffer.BlockCopy(_buffer, _offset, result, 0, len);
            _offset += len;
            return result;
        }
    }
}
