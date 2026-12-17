using System;
using System.Buffers.Binary;
using System.Text;

namespace CoopDivers.Core.Protocol;

public sealed class NetWriter
{
    private byte[] _buffer;
    private int _position;

    public NetWriter(int initialCapacity = 256)
    {
        _buffer = new byte[Math.Max(16, initialCapacity)];
        _position = 0;
    }

    public int Length => _position;

    public void Reset() => _position = 0;

    public byte[] ToArray()
    {
        var result = new byte[_position];
        Buffer.BlockCopy(_buffer, 0, result, 0, _position);
        return result;
    }

    public ReadOnlySpan<byte> AsSpan() => new ReadOnlySpan<byte>(_buffer, 0, _position);

    private void EnsureCapacity(int additional)
    {
        var required = _position + additional;
        if (required <= _buffer.Length)
            return;
        var next = _buffer.Length * 2;
        while (next < required)
            next *= 2;
        Array.Resize(ref _buffer, next);
    }

    public void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _buffer[_position++] = value;
    }

    public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteUInt16(ushort value)
    {
        EnsureCapacity(2);
        BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(_position, 2), value);
        _position += 2;
    }

    public void WriteInt32(int value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    public void WriteUInt32(uint value)
    {
        EnsureCapacity(4);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_position, 4), value);
        _position += 4;
    }

    public void WriteUInt64(ulong value)
    {
        EnsureCapacity(8);
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.AsSpan(_position, 8), value);
        _position += 8;
    }

    public void WriteSingle(float value)
    {
        EnsureCapacity(4);
        var bits = BitConverter.SingleToInt32Bits(float.IsFinite(value) ? value : 0f);
        BinaryPrimitives.WriteInt32LittleEndian(_buffer.AsSpan(_position, 4), bits);
        _position += 4;
    }

    public void WriteString(string? value, int maxUtf8Bytes = 1024)
    {
        if (string.IsNullOrEmpty(value))
        {
            WriteUInt16(0);
            return;
        }
        var bytes = Encoding.UTF8.GetBytes(value);
        var count = Math.Min(bytes.Length, Math.Min(maxUtf8Bytes, ushort.MaxValue));
        WriteUInt16((ushort)count);
        EnsureCapacity(count);
        Buffer.BlockCopy(bytes, 0, _buffer, _position, count);
        _position += count;
    }

    public void WriteBytes(byte[]? data)
    {
        if (data == null || data.Length == 0)
        {
            WriteUInt16(0);
            return;
        }
        if (data.Length > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(data), "Byte array exceeds ushort length");
        WriteUInt16((ushort)data.Length);
        EnsureCapacity(data.Length);
        Buffer.BlockCopy(data, 0, _buffer, _position, data.Length);
        _position += data.Length;
    }
}

public ref struct NetReader
{
    private readonly ReadOnlySpan<byte> _span;
    private int _position;

    public NetReader(ReadOnlySpan<byte> span)
    {
        _span = span;
        _position = 0;
    }

    public int Remaining => _span.Length - _position;
    public int Position => _position;

    private void Require(int count)
    {
        if (count < 0 || _position + count > _span.Length)
            throw new InvalidOperationException($"Packet truncated: need {count} bytes at {_position}/{_span.Length}");
    }

    public byte ReadByte()
    {
        Require(1);
        return _span[_position++];
    }

    public bool ReadBool() => ReadByte() != 0;

    public ushort ReadUInt16()
    {
        Require(2);
        var value = BinaryPrimitives.ReadUInt16LittleEndian(_span.Slice(_position, 2));
        _position += 2;
        return value;
    }

    public int ReadInt32()
    {
        Require(4);
        var value = BinaryPrimitives.ReadInt32LittleEndian(_span.Slice(_position, 4));
        _position += 4;
        return value;
    }

    public uint ReadUInt32()
    {
        Require(4);
        var value = BinaryPrimitives.ReadUInt32LittleEndian(_span.Slice(_position, 4));
        _position += 4;
        return value;
    }

    public ulong ReadUInt64()
    {
        Require(8);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(_span.Slice(_position, 8));
        _position += 8;
        return value;
    }

    public float ReadSingle()
    {
        Require(4);
        var bits = BinaryPrimitives.ReadInt32LittleEndian(_span.Slice(_position, 4));
        _position += 4;
        var val = BitConverter.Int32BitsToSingle(bits);
        return float.IsFinite(val) ? val : 0f;
    }

    public string ReadString(int maxUtf8Bytes = 1024)
    {
        var len = ReadUInt16();
        if (len == 0)
            return string.Empty;
        if (len > maxUtf8Bytes)
            throw new InvalidOperationException($"String length {len} exceeds max {maxUtf8Bytes}");
        Require(len);
        var str = Encoding.UTF8.GetString(_span.Slice(_position, len));
        _position += len;
        return str;
    }

    public byte[] ReadBytes(int maxBytes = 4096)
    {
        var len = ReadUInt16();
        if (len == 0)
            return Array.Empty<byte>();
        if (len > maxBytes)
            throw new InvalidOperationException($"Byte array length {len} exceeds max {maxBytes}");
        Require(len);
        var result = _span.Slice(_position, len).ToArray();
        _position += len;
        return result;
    }
}
