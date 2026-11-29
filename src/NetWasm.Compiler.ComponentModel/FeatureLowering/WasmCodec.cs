// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

// A value type: a one-byte code, and for (ref null ht) and (ref ht) its heap type.
internal readonly record struct WasmValType(byte Code, long Heap = 0)
{
    public const byte I32Code = 0x7F;
    public const byte I64Code = 0x7E;
    public const byte F32Code = 0x7D;
    public const byte F64Code = 0x7C;
    public const byte V128Code = 0x7B;
    public const byte ExnRefCode = 0x69;
    public const byte NullableRef = 0x63;
    public const byte NonNullableRef = 0x64;
    // The heap type exn, 0x69, read as a signed LEB128.
    private const long ExnHeap = -0x17;

    public static readonly WasmValType I32 = new(I32Code);
    public static readonly WasmValType I64 = new(I64Code);
    public static readonly WasmValType F32 = new(F32Code);
    public static readonly WasmValType F64 = new(F64Code);
    public static readonly WasmValType V128 = new(V128Code);
    // A reference whose exact heap type no lowering needs.
    public static readonly WasmValType FuncRef = new(0x70);

    public bool IsV128 => Code == V128Code;

    public bool IsExnRef => Code == ExnRefCode ||
        (Code is NullableRef or NonNullableRef && Heap == ExnHeap);
}

internal sealed class WasmReader(byte[] bytes, int position = 0, int end = -1)
{
    private readonly byte[] _bytes = bytes;
    private readonly int _end = end < 0 ? bytes.Length : end;

    public int Position { get; set; } = position;
    public bool AtEnd => Position >= _end;
    public int End => _end;

    public byte Byte()
    {
        if (Position >= _end)
            throw Invalid("is truncated");
        return _bytes[Position++];
    }

    public byte Peek()
    {
        if (Position >= _end)
            throw Invalid("is truncated");
        return _bytes[Position];
    }

    public uint U32()
    {
        var value = U64();
        if (value > uint.MaxValue)
            throw Invalid("has an unsigned LEB128 value that overflows 32 bits");
        return (uint)value;
    }

    public ulong U64()
    {
        ulong value = 0;
        for (var shift = 0; shift < 70; shift += 7)
        {
            var next = Byte();
            value |= (ulong)(next & 0x7F) << shift;
            if ((next & 0x80) == 0)
                return value;
        }
        throw Invalid("has a LEB128 value longer than ten bytes");
    }

    public long S64()
    {
        long value = 0;
        var shift = 0;
        byte next;
        do
        {
            if (shift >= 70)
                throw Invalid("has a LEB128 value longer than ten bytes");
            next = Byte();
            value |= (long)(next & 0x7F) << shift;
            shift += 7;
        }
        while ((next & 0x80) != 0);
        if (shift < 64 && (next & 0x40) != 0)
            value |= -1L << shift;
        return value;
    }

    public byte[] Take(int count)
    {
        if (count < 0 || Position + count > _end)
            throw Invalid("is truncated");
        var result = _bytes.AsSpan(Position, count).ToArray();
        Position += count;
        return result;
    }

    public string Name() => Encoding.UTF8.GetString(Take(checked((int)U32())));

    public WasmValType ValType()
    {
        var code = Byte();
        if (code is WasmValType.NullableRef or WasmValType.NonNullableRef)
            return new(code, S64());
        if (code is WasmValType.I32Code or WasmValType.I64Code or WasmValType.F32Code or WasmValType.F64Code or
            WasmValType.V128Code || code is >= 0x69 and <= 0x74)
            return new(code);
        throw Invalid($"has an unsupported value type 0x{code:x2}");
    }

    public static Exception Invalid(string message) =>
        ComponentException.Invalid("the core module being lowered " + message);
}

internal sealed class WasmWriter
{
    private readonly List<byte> _stream = [];

    public int Length => _stream.Count;

    public WasmWriter Byte(byte value)
    {
        _stream.Add(value);
        return this;
    }

    public WasmWriter Bytes(ReadOnlySpan<byte> value)
    {
        _stream.AddRange(value);
        return this;
    }

    public WasmWriter U32(uint value) => U64(value);

    public WasmWriter U64(ulong value)
    {
        do
        {
            var next = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0)
                next |= 0x80;
            _stream.Add(next);
        }
        while (value != 0);
        return this;
    }

    public WasmWriter S64(long value)
    {
        while (true)
        {
            var next = (byte)(value & 0x7F);
            value >>= 7;
            if ((value == 0 && (next & 0x40) == 0) || (value == -1 && (next & 0x40) != 0))
            {
                _stream.Add(next);
                return this;
            }
            _stream.Add((byte)(next | 0x80));
        }
    }

    public WasmWriter Name(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        U32((uint)bytes.Length);
        return Bytes(bytes);
    }

    public WasmWriter ValType(WasmValType type)
    {
        Byte(type.Code);
        if (type.Code is WasmValType.NullableRef or WasmValType.NonNullableRef)
            S64(type.Heap);
        return this;
    }

    public byte[] ToArray() => _stream.ToArray();
}
