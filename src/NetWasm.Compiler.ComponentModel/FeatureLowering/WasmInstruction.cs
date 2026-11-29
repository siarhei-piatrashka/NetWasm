// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

internal enum WasmBlockTypeKind
{
    Empty,
    Value,
    Index,
}

internal readonly record struct WasmBlockType(WasmBlockTypeKind Kind, WasmValType Value = default, uint Index = 0)
{
    public static readonly WasmBlockType Empty = new(WasmBlockTypeKind.Empty);

    public static WasmBlockType Read(WasmReader reader)
    {
        var first = reader.Peek();
        if (first == 0x40)
        {
            reader.Byte();
            return Empty;
        }
        if (first is WasmValType.NullableRef or WasmValType.NonNullableRef || (first & 0x80) == 0 && first >= 0x40)
            return new(WasmBlockTypeKind.Value, reader.ValType());
        var index = reader.S64();
        if (index < 0 || index > uint.MaxValue)
            throw WasmReader.Invalid("has an invalid block type");
        return new(WasmBlockTypeKind.Index, Index: (uint)index);
    }

    public void Write(WasmWriter writer)
    {
        switch (Kind)
        {
            case WasmBlockTypeKind.Empty:
                writer.Byte(0x40);
                break;
            case WasmBlockTypeKind.Value:
                writer.ValType(Value);
                break;
            default:
                writer.S64(Index);
                break;
        }
    }
}

internal readonly record struct WasmMemArg(uint Align, uint Memory, ulong Offset)
{
    public static WasmMemArg Read(WasmReader reader)
    {
        var flags = reader.U32();
        var memory = 0u;
        if ((flags & 0x40) != 0)
            memory = reader.U32();
        return new(flags & ~0x40u, memory, reader.U64());
    }

    public void Write(WasmWriter writer)
    {
        if (Memory == 0)
            writer.U32(Align);
        else
            writer.U32(Align | 0x40).U32(Memory);
        writer.U64(Offset);
    }
}

internal readonly record struct WasmCatch(byte Kind, uint Tag, uint Label)
{
    public const byte CatchKind = 0;
    public const byte CatchRefKind = 1;
    public const byte CatchAllKind = 2;
    public const byte CatchAllRefKind = 3;

    public bool HasTag => Kind is CatchKind or CatchRefKind;
}

// One decoded instruction. Op is the opcode byte, or for a prefixed instruction the prefix
// shifted left by 16 bits and its subopcode.
internal sealed class WasmInstruction
{
    public const int Misc = 0xFC << 16;
    public const int Simd = 0xFD << 16;

    public int Start;
    public int End;
    public int Op;
    public WasmBlockType Block;
    public uint Index;
    public uint Index2;
    public long Constant;
    public WasmMemArg Memory;
    public byte Lane;
    public byte[]? Bytes16;
    public uint[]? Labels;
    public WasmCatch[]? Catches;
    public WasmValType[]? Types;

    public bool IsSimd => (Op & ~0xFFFF) == Simd;
    public int SimdOp => Op & 0xFFFF;

    public static WasmInstruction Read(WasmReader reader)
    {
        var instruction = new WasmInstruction { Start = reader.Position };
        var opcode = reader.Byte();
        instruction.Op = opcode;
        switch (opcode)
        {
            case 0x00: case 0x01: case 0x05: case 0x0A: case 0x0B: case 0x0F: case 0x19: case 0x1A: case 0x1B:
            case 0xD1: case 0xD3: case 0xD4:
                break;
            case 0x02: case 0x03: case 0x04: case 0x06:
                instruction.Block = WasmBlockType.Read(reader);
                break;
            case 0x07: case 0x08: case 0x09: case 0x0C: case 0x0D: case 0x18: case 0xD5: case 0xD6:
            case 0x10: case 0x12: case 0xD2: case 0x14: case 0x15:
            case 0x20: case 0x21: case 0x22: case 0x23: case 0x24: case 0x25: case 0x26:
            case 0x3F: case 0x40:
                instruction.Index = reader.U32();
                break;
            case 0x0E:
                {
                    var count = reader.U32();
                    var labels = new uint[checked((int)count + 1)];
                    for (var label = 0; label < labels.Length; label++)
                        labels[label] = reader.U32();
                    instruction.Labels = labels;
                    break;
                }
            case 0x11: case 0x13:
                instruction.Index = reader.U32();
                instruction.Index2 = reader.U32();
                break;
            case 0x1C:
                {
                    var count = reader.U32();
                    var types = new WasmValType[count];
                    for (var type = 0; type < types.Length; type++)
                        types[type] = reader.ValType();
                    instruction.Types = types;
                    break;
                }
            case 0x1F:
                {
                    instruction.Block = WasmBlockType.Read(reader);
                    var count = reader.U32();
                    var catches = new WasmCatch[count];
                    for (var clause = 0; clause < catches.Length; clause++)
                    {
                        var kind = reader.Byte();
                        if (kind > WasmCatch.CatchAllRefKind)
                            throw WasmReader.Invalid($"has an unknown try_table catch kind {kind}");
                        var tag = kind is WasmCatch.CatchKind or WasmCatch.CatchRefKind ? reader.U32() : 0;
                        catches[clause] = new(kind, tag, reader.U32());
                    }
                    instruction.Catches = catches;
                    break;
                }
            case 0x41: case 0x42:
                instruction.Constant = reader.S64();
                break;
            case 0x43:
                instruction.Bytes16 = reader.Take(4);
                break;
            case 0x44:
                instruction.Bytes16 = reader.Take(8);
                break;
            case 0xD0:
                instruction.Constant = reader.S64();
                break;
            case 0xFC:
                ReadMiscellaneous(reader, instruction);
                break;
            case 0xFD:
                ReadSimd(reader, instruction);
                break;
            default:
                if (opcode is >= 0x28 and <= 0x3E)
                    instruction.Memory = WasmMemArg.Read(reader);
                else if (opcode is not (>= 0x45 and <= 0xC4))
                    throw WasmReader.Invalid(
                        $"has opcode 0x{opcode:x2} at byte {instruction.Start}, which feature lowering does not support");
                break;
        }
        instruction.End = reader.Position;
        return instruction;
    }

    private static void ReadMiscellaneous(WasmReader reader, WasmInstruction instruction)
    {
        var sub = reader.U32();
        instruction.Op = Misc | (int)sub;
        switch (sub)
        {
            case <= 7:
                break;
            case 8: case 12: case 10: case 14:
                instruction.Index = reader.U32();
                instruction.Index2 = reader.U32();
                break;
            case 9: case 11: case 13: case 15: case 16: case 17:
                instruction.Index = reader.U32();
                break;
            default:
                throw WasmReader.Invalid($"has the 0xFC subopcode {sub}, which feature lowering does not support");
        }
    }

    private static void ReadSimd(WasmReader reader, WasmInstruction instruction)
    {
        var sub = reader.U32();
        if (sub > 0xFF || WasmSimdOperations.Signature(sub) is null)
            throw WasmReader.Invalid($"has the SIMD subopcode {sub}, which feature lowering does not support");
        instruction.Op = Simd | (int)sub;
        switch (sub)
        {
            case <= 11: case 92: case 93:
                instruction.Memory = WasmMemArg.Read(reader);
                break;
            case 12: case 13:
                instruction.Bytes16 = reader.Take(16);
                break;
            case >= 21 and <= 34:
                instruction.Lane = reader.Byte();
                break;
            case >= 84 and <= 91:
                instruction.Memory = WasmMemArg.Read(reader);
                instruction.Lane = reader.Byte();
                break;
        }
    }
}
