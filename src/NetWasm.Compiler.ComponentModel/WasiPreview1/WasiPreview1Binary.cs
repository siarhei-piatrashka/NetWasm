// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.Text;
using NetWasm.Compiler.Core;

namespace NetWasm.Compiler.ComponentModel.WasiPreview1;

internal static class WasiPreview1ValueTypes
{
    public const byte I32 = 0x7F;
    public const byte I64 = 0x7E;
    public const byte F32 = 0x7D;
    public const byte F64 = 0x7C;
    public const byte V128 = 0x7B;
    public const byte FuncRef = 0x70;
    public const byte ExternRef = 0x6F;

    public static bool IsSupported(byte type) =>
        type is I32 or I64 or F32 or F64 or V128 or FuncRef or ExternRef;

    public static string Text(byte type) => type switch
    {
        I32 => "i32",
        I64 => "i64",
        F32 => "f32",
        F64 => "f64",
        V128 => "v128",
        FuncRef => "funcref",
        ExternRef => "externref",
        _ => $"0x{type:x2}",
    };
}

internal sealed class WasiPreview1Reader(byte[] bytes, int start, int end)
{
    public WasiPreview1Reader(byte[] bytes) : this(bytes, 0, bytes.Length)
    {
    }

    public int Position { get; set; } = start;

    public int End { get; } = end;

    public bool AtEnd => Position >= End;

    public byte[] Bytes { get; } = bytes;

    public byte Byte()
    {
        if (Position >= End)
        {
            throw Invalid("module is truncated");
        }
        return Bytes[Position++];
    }

    public uint U32()
    {
        var value = U64();
        return value > uint.MaxValue
            ? throw Invalid("module contains an out of range unsigned LEB128 value")
            : (uint)value;
    }

    public ulong U64()
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var next = Byte();
            if (shift >= 70)
            {
                throw Invalid("module contains an invalid unsigned LEB128 value");
            }
            if (shift < 64)
            {
                value |= (ulong)(next & 0x7F) << shift;
            }
            if ((next & 0x80) == 0)
            {
                return value;
            }
        }
    }

    public long S64()
    {
        long value = 0;
        var shift = 0;
        byte next;
        do
        {
            next = Byte();
            if (shift >= 70)
            {
                throw Invalid("module contains an invalid signed LEB128 value");
            }
            if (shift < 64)
            {
                value |= (long)(next & 0x7F) << shift;
            }
            shift += 7;
        }
        while ((next & 0x80) != 0);
        if (shift < 64 && (next & 0x40) != 0)
        {
            value |= -1L << shift;
        }
        return value;
    }

    public void SkipLeb()
    {
        while ((Byte() & 0x80) != 0)
        {
        }
    }

    public ReadOnlySpan<byte> Span(int count)
    {
        if (count < 0 || Position > End - count)
        {
            throw Invalid("module is truncated");
        }
        var span = Bytes.AsSpan(Position, count);
        Position += count;
        return span;
    }

    public string Name()
    {
        var length = U32();
        try
        {
            return new UTF8Encoding(false, true).GetString(Span(checked((int)length)));
        }
        catch (DecoderFallbackException)
        {
            throw Invalid("module contains a name that is not valid UTF-8");
        }
    }

    public static CompilerException Invalid(string message) =>
        ComponentException.Invalid("WASI Preview 1 module: " + message);
}

internal sealed class WasiPreview1Writer
{
    private readonly List<byte> _bytes = [];

    public int Length => _bytes.Count;

    public WasiPreview1Writer Byte(byte value)
    {
        _bytes.Add(value);
        return this;
    }

    public WasiPreview1Writer Bytes(ReadOnlySpan<byte> value)
    {
        foreach (var item in value)
        {
            _bytes.Add(item);
        }
        return this;
    }

    public WasiPreview1Writer U32(uint value)
    {
        do
        {
            var next = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0)
            {
                next |= 0x80;
            }
            _bytes.Add(next);
        }
        while (value != 0);
        return this;
    }

    public WasiPreview1Writer S64(long value)
    {
        while (true)
        {
            var next = (byte)(value & 0x7F);
            value >>= 7;
            var done = (value == 0 && (next & 0x40) == 0) || (value == -1 && (next & 0x40) != 0);
            _bytes.Add(done ? next : (byte)(next | 0x80));
            if (done)
            {
                return this;
            }
        }
    }

    public WasiPreview1Writer Name(string value)
    {
        var encoded = Encoding.UTF8.GetBytes(value);
        U32((uint)encoded.Length);
        return Bytes(encoded);
    }

    public WasiPreview1Writer Append(WasiPreview1Writer other)
    {
        _bytes.AddRange(other._bytes);
        return this;
    }

    public WasiPreview1Writer Section(byte id, WasiPreview1Writer payload)
    {
        Byte(id);
        U32((uint)payload.Length);
        return Append(payload);
    }

    public byte[] ToArray() => [.. _bytes];
}

// A function signature in core value types.
internal sealed record WasiPreview1FunctionType(byte[] Parameters, byte[] Results)
{
    public string Key => Convert.ToHexString(Parameters) + ">" + Convert.ToHexString(Results);

    public bool Matches(WasiPreview1FunctionType other) =>
        Parameters.AsSpan().SequenceEqual(other.Parameters) && Results.AsSpan().SequenceEqual(other.Results);

    public static WasiPreview1FunctionType Read(WasiPreview1Reader reader)
    {
        if (reader.Byte() != 0x60)
        {
            throw WasiPreview1Reader.Invalid("module declares a type that is not a function type");
        }
        return new(ReadTypes(reader), ReadTypes(reader));
    }

    public void Write(WasiPreview1Writer writer)
    {
        writer.Byte(0x60).U32((uint)Parameters.Length).Bytes(Parameters)
            .U32((uint)Results.Length).Bytes(Results);
    }

    private static byte[] ReadTypes(WasiPreview1Reader reader)
    {
        var count = reader.U32();
        var types = new byte[count];
        for (var index = 0; index < types.Length; index++)
        {
            types[index] = ValueType(reader);
        }
        return types;
    }

    public static byte ValueType(WasiPreview1Reader reader)
    {
        var type = reader.Byte();
        return WasiPreview1ValueTypes.IsSupported(type)
            ? type
            : throw WasiPreview1Reader.Invalid($"module uses value type 0x{type:x2}, which WASI Preview 1 output does not support");
    }
}

internal sealed record WasiPreview1Import(string Module, string Name, byte Kind, uint TypeIndex)
{
    public const byte Function = 0;
}
