// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

/// <summary>
/// Builds the scalar functions that replace SIMD instructions. A v128 is passed and returned as
/// two i64 values, its low and high eight bytes; each function computes every lane with scalar
/// instructions and packs the lanes back into the pair.
/// </summary>
internal sealed class WasmSimdHelperBuilder
{
    // Every helper declares these locals after its parameters: two i32 temporaries.
    public static readonly WasmValType[] Locals = [WasmValType.I32, WasmValType.I32];

    private enum Lane
    {
        I8,
        I16,
        I32,
        I64,
        F32,
        F64,
    }

    private readonly WasmWriter _code = new();
    private readonly uint _temp0;
    private readonly uint _temp1;

    private WasmSimdHelperBuilder(int parameters)
    {
        _temp0 = (uint)parameters;
        _temp1 = (uint)parameters + 1;
    }

    public static List<WasmValType> Flatten(string operands, bool memory64)
    {
        var types = new List<WasmValType>();
        foreach (var operand in operands)
        {
            switch (operand)
            {
                case 'v':
                    types.Add(WasmValType.I64);
                    types.Add(WasmValType.I64);
                    break;
                case 'i':
                    types.Add(WasmValType.I32);
                    break;
                case 'l':
                    types.Add(WasmValType.I64);
                    break;
                case 'f':
                    types.Add(WasmValType.F32);
                    break;
                case 'd':
                    types.Add(WasmValType.F64);
                    break;
                case 'a':
                    types.Add(memory64 ? WasmValType.I64 : WasmValType.I32);
                    break;
            }
        }
        return types;
    }

    // The instructions (ending with end) of the helper for SIMD subopcode op, whose lane
    // immediate is lane and whose shuffle mask is mask.
    public static byte[] Build(int op, byte lane, byte[]? mask)
    {
        var signature = WasmSimdOperations.Signature((uint)op)!.Value;
        var builder = new WasmSimdHelperBuilder(Flatten(signature.Inputs, false).Count);
        builder.Emit(op, lane, mask);
        builder._code.Byte(0x0B);
        return builder._code.ToArray();
    }

    private void Emit(int op, byte lane, byte[]? mask)
    {
        switch (op)
        {
            case 13:
                if (mask is null || mask.Length != 16)
                    throw WasmReader.Invalid("has an i8x16.shuffle without a 16-byte mask");
                foreach (var selector in mask)
                {
                    if (selector >= 32)
                        throw WasmReader.Invalid("has an i8x16.shuffle lane index of 32 or more");
                }
                Pack(Lane.I8, k => Unsigned(mask[k] < 16 ? 0 : 1, 8, mask[k] & 15));
                return;
            case 14:
                Pack(Lane.I8, Swizzle);
                return;
            case 15: Pack(Lane.I8, _ => Get(0)); return;
            case 16: Pack(Lane.I16, _ => Get(0)); return;
            case 17: Pack(Lane.I32, _ => Get(0)); return;
            case 18: Pack(Lane.I64, _ => Get(0)); return;
            case 19: Pack(Lane.F32, _ => Get(0)); return;
            case 20: Pack(Lane.F64, _ => Get(0)); return;
            case 21: CheckLane(lane, 16); Signed(0, 8, lane); return;
            case 22: CheckLane(lane, 16); Unsigned(0, 8, lane); return;
            case 23: CheckLane(lane, 16); Pack(Lane.I8, k => Replace(k, lane, () => Unsigned(0, 8, k))); return;
            case 24: CheckLane(lane, 8); Signed(0, 16, lane); return;
            case 25: CheckLane(lane, 8); Unsigned(0, 16, lane); return;
            case 26: CheckLane(lane, 8); Pack(Lane.I16, k => Replace(k, lane, () => Unsigned(0, 16, k))); return;
            case 27: CheckLane(lane, 4); Unsigned(0, 32, lane); return;
            case 28: CheckLane(lane, 4); Pack(Lane.I32, k => Replace(k, lane, () => Unsigned(0, 32, k))); return;
            case 29: CheckLane(lane, 2); Word(0, lane); return;
            case 30: CheckLane(lane, 2); Pack(Lane.I64, k => Replace(k, lane, () => Word(0, k))); return;
            case 31: CheckLane(lane, 4); Float(0, lane); return;
            case 32: CheckLane(lane, 4); Pack(Lane.F32, k => Replace(k, lane, () => Float(0, k))); return;
            case 33: CheckLane(lane, 2); Double(0, lane); return;
            case 34: CheckLane(lane, 2); Pack(Lane.F64, k => Replace(k, lane, () => Double(0, k))); return;
            case >= 35 and <= 64:
                {
                    var bits = op < 45 ? 8 : op < 55 ? 16 : 32;
                    var relation = (op - 35) % 10;
                    var signed = relation is 2 or 4 or 6 or 8;
                    Pack(bits == 8 ? Lane.I8 : bits == 16 ? Lane.I16 : Lane.I32, k =>
                    {
                        I32(0);
                        Integer(0, bits, k, signed);
                        Integer(1, bits, k, signed);
                        Op((byte)(0x46 + relation));
                        Op(0x6B);
                    });
                    return;
                }
            case >= 65 and <= 70:
                Pack(Lane.I32, k =>
                {
                    I32(0);
                    Float(0, k);
                    Float(1, k);
                    Op((byte)(0x5B + op - 65));
                    Op(0x6B);
                });
                return;
            case >= 71 and <= 76:
                Pack(Lane.I64, k =>
                {
                    I64(0);
                    Double(0, k);
                    Double(1, k);
                    Op((byte)(0x61 + op - 71));
                    Op(0xAD);
                    Op(0x7D);
                });
                return;
            case 77: Pack(Lane.I64, k => { Word(0, k); I64(-1); Op(0x85); }); return;
            case 78: Pack(Lane.I64, k => { Word(0, k); Word(1, k); Op(0x83); }); return;
            case 79: Pack(Lane.I64, k => { Word(0, k); Word(1, k); I64(-1); Op(0x85); Op(0x83); }); return;
            case 80: Pack(Lane.I64, k => { Word(0, k); Word(1, k); Op(0x84); }); return;
            case 81: Pack(Lane.I64, k => { Word(0, k); Word(1, k); Op(0x85); }); return;
            case 82:
                Pack(Lane.I64, k =>
                {
                    Word(0, k);
                    Word(2, k);
                    Op(0x83);
                    Word(1, k);
                    Word(2, k);
                    I64(-1);
                    Op(0x85);
                    Op(0x83);
                    Op(0x84);
                });
                return;
            case 83:
                Word(0, 0);
                Word(0, 1);
                Op(0x84);
                Op(0x50);
                Op(0x45);
                return;
            case 94: Pack(Lane.F32, k => { if (k < 2) { Double(0, k); Op(0xB6); } else F32Zero(); }); return;
            case 95: Pack(Lane.F64, k => { Float(0, k); Op(0xBB); }); return;
            case 96: Pack(Lane.I8, k => Abs(8, k)); return;
            case 97: Pack(Lane.I8, k => { I32(0); Unsigned(0, 8, k); Op(0x6B); }); return;
            case 98: Pack(Lane.I8, k => { Unsigned(0, 8, k); Op(0x69); }); return;
            case 99: AllTrue(8); return;
            case 100: Bitmask(8); return;
            case 101: Pack(Lane.I8, k => { Narrowed(16, k, 8); Clamp(-128, 127); }); return;
            case 102: Pack(Lane.I8, k => { Narrowed(16, k, 8); Clamp(0, 255); }); return;
            case >= 103 and <= 106: Pack(Lane.F32, k => { Float(0, k); Op((byte)(0x8D + op - 103)); }); return;
            case 107: Pack(Lane.I8, k => { Unsigned(0, 8, k); Count(7); Op(0x74); }); return;
            case 108: Pack(Lane.I8, k => { Signed(0, 8, k); Count(7); Op(0x75); }); return;
            case 109: Pack(Lane.I8, k => { Unsigned(0, 8, k); Count(7); Op(0x76); }); return;
            case >= 110 and <= 115: AddSub(8, op - 110); return;
            case 116: Pack(Lane.F64, k => { Double(0, k); Op(0x9B); }); return;
            case 117: Pack(Lane.F64, k => { Double(0, k); Op(0x9C); }); return;
            case >= 118 and <= 121: MinMax(8, op - 118); return;
            case 122: Pack(Lane.F64, k => { Double(0, k); Op(0x9D); }); return;
            case 123: Average(8); return;
            case 124: Pack(Lane.I16, k => { Signed(0, 8, 2 * k); Signed(0, 8, 2 * k + 1); Op(0x6A); }); return;
            case 125: Pack(Lane.I16, k => { Unsigned(0, 8, 2 * k); Unsigned(0, 8, 2 * k + 1); Op(0x6A); }); return;
            case 126: Pack(Lane.I32, k => { Signed(0, 16, 2 * k); Signed(0, 16, 2 * k + 1); Op(0x6A); }); return;
            case 127: Pack(Lane.I32, k => { Unsigned(0, 16, 2 * k); Unsigned(0, 16, 2 * k + 1); Op(0x6A); }); return;
            case 128: Pack(Lane.I16, k => Abs(16, k)); return;
            case 129: Pack(Lane.I16, k => { I32(0); Unsigned(0, 16, k); Op(0x6B); }); return;
            case 130:
                Pack(Lane.I16, k =>
                {
                    Signed(0, 16, k);
                    Signed(1, 16, k);
                    Op(0x6C);
                    I32(0x4000);
                    Op(0x6A);
                    I32(15);
                    Op(0x75);
                    Clamp(-32768, 32767);
                });
                return;
            case 131: AllTrue(16); return;
            case 132: Bitmask(16); return;
            case 133: Pack(Lane.I16, k => { Narrowed(32, k, 4); Clamp(-32768, 32767); }); return;
            case 134: Pack(Lane.I16, k => { Narrowed(32, k, 4); Clamp(0, 65535); }); return;
            case 135: Pack(Lane.I16, k => Signed(0, 8, k)); return;
            case 136: Pack(Lane.I16, k => Signed(0, 8, k + 8)); return;
            case 137: Pack(Lane.I16, k => Unsigned(0, 8, k)); return;
            case 138: Pack(Lane.I16, k => Unsigned(0, 8, k + 8)); return;
            case 139: Pack(Lane.I16, k => { Unsigned(0, 16, k); Count(15); Op(0x74); }); return;
            case 140: Pack(Lane.I16, k => { Signed(0, 16, k); Count(15); Op(0x75); }); return;
            case 141: Pack(Lane.I16, k => { Unsigned(0, 16, k); Count(15); Op(0x76); }); return;
            case >= 142 and <= 147: AddSub(16, op - 142); return;
            case 148: Pack(Lane.F64, k => { Double(0, k); Op(0x9E); }); return;
            case 149: Pack(Lane.I16, k => { Unsigned(0, 16, k); Unsigned(1, 16, k); Op(0x6C); }); return;
            case >= 150 and <= 153: MinMax(16, op - 150); return;
            case 155: Average(16); return;
            case >= 156 and <= 159: ExtendedMultiply(Lane.I16, 8, op - 156); return;
            case 160: Pack(Lane.I32, k => Abs(32, k)); return;
            case 161: Pack(Lane.I32, k => { I32(0); Unsigned(0, 32, k); Op(0x6B); }); return;
            case 163: AllTrue(32); return;
            case 164: Bitmask(32); return;
            case 167: Pack(Lane.I32, k => Signed(0, 16, k)); return;
            case 168: Pack(Lane.I32, k => Signed(0, 16, k + 4)); return;
            case 169: Pack(Lane.I32, k => Unsigned(0, 16, k)); return;
            case 170: Pack(Lane.I32, k => Unsigned(0, 16, k + 4)); return;
            case 171: Pack(Lane.I32, k => { Unsigned(0, 32, k); Count(31); Op(0x74); }); return;
            case 172: Pack(Lane.I32, k => { Unsigned(0, 32, k); Count(31); Op(0x75); }); return;
            case 173: Pack(Lane.I32, k => { Unsigned(0, 32, k); Count(31); Op(0x76); }); return;
            case 174: Pack(Lane.I32, k => { Unsigned(0, 32, k); Unsigned(1, 32, k); Op(0x6A); }); return;
            case 177: Pack(Lane.I32, k => { Unsigned(0, 32, k); Unsigned(1, 32, k); Op(0x6B); }); return;
            case 181: Pack(Lane.I32, k => { Unsigned(0, 32, k); Unsigned(1, 32, k); Op(0x6C); }); return;
            case >= 182 and <= 185: MinMax(32, op - 182); return;
            case 186:
                Pack(Lane.I32, k =>
                {
                    Signed(0, 16, 2 * k);
                    Signed(1, 16, 2 * k);
                    Op(0x6C);
                    Signed(0, 16, 2 * k + 1);
                    Signed(1, 16, 2 * k + 1);
                    Op(0x6C);
                    Op(0x6A);
                });
                return;
            case >= 188 and <= 191: ExtendedMultiply(Lane.I32, 16, op - 188); return;
            case 192:
                Pack(Lane.I64, k =>
                {
                    I64(0);
                    Word(0, k);
                    Op(0x7D);
                    Word(0, k);
                    Word(0, k);
                    I64(0);
                    Op(0x53);
                    Op(0x1B);
                });
                return;
            case 193: Pack(Lane.I64, k => { I64(0); Word(0, k); Op(0x7D); }); return;
            case 195: AllTrue(64); return;
            case 196: Bitmask(64); return;
            case 199: Pack(Lane.I64, k => { Unsigned(0, 32, k); Op(0xAC); }); return;
            case 200: Pack(Lane.I64, k => { Unsigned(0, 32, k + 2); Op(0xAC); }); return;
            case 201: Pack(Lane.I64, k => { Unsigned(0, 32, k); Op(0xAD); }); return;
            case 202: Pack(Lane.I64, k => { Unsigned(0, 32, k + 2); Op(0xAD); }); return;
            case 203: Pack(Lane.I64, k => { Word(0, k); Count(63); Op(0xAD); Op(0x86); }); return;
            case 204: Pack(Lane.I64, k => { Word(0, k); Count(63); Op(0xAD); Op(0x87); }); return;
            case 205: Pack(Lane.I64, k => { Word(0, k); Count(63); Op(0xAD); Op(0x88); }); return;
            case 206: Pack(Lane.I64, k => { Word(0, k); Word(1, k); Op(0x7C); }); return;
            case 209: Pack(Lane.I64, k => { Word(0, k); Word(1, k); Op(0x7D); }); return;
            case 213: Pack(Lane.I64, k => { Word(0, k); Word(1, k); Op(0x7E); }); return;
            case >= 214 and <= 219:
                {
                    byte[] relations = [0x51, 0x52, 0x53, 0x55, 0x57, 0x59];
                    Pack(Lane.I64, k =>
                    {
                        I64(0);
                        Word(0, k);
                        Word(1, k);
                        Op(relations[op - 214]);
                        Op(0xAD);
                        Op(0x7D);
                    });
                    return;
                }
            case >= 220 and <= 223:
                {
                    var offset = (op - 220) % 2 == 0 ? 0 : 2;
                    var extend = op < 222 ? (byte)0xAC : (byte)0xAD;
                    Pack(Lane.I64, k =>
                    {
                        Unsigned(0, 32, k + offset);
                        Op(extend);
                        Unsigned(1, 32, k + offset);
                        Op(extend);
                        Op(0x7E);
                    });
                    return;
                }
            case 224: Pack(Lane.F32, k => { Float(0, k); Op(0x8B); }); return;
            case 225: Pack(Lane.F32, k => { Float(0, k); Op(0x8C); }); return;
            case 227: Pack(Lane.F32, k => { Float(0, k); Op(0x91); }); return;
            case >= 228 and <= 233: Pack(Lane.F32, k => { Float(0, k); Float(1, k); Op((byte)(0x92 + op - 228)); }); return;
            case 234: Pack(Lane.F32, k => { Float(1, k); Float(0, k); Float(1, k); Float(0, k); Op(0x5D); Op(0x1B); }); return;
            case 235: Pack(Lane.F32, k => { Float(1, k); Float(0, k); Float(0, k); Float(1, k); Op(0x5D); Op(0x1B); }); return;
            case 236: Pack(Lane.F64, k => { Double(0, k); Op(0x99); }); return;
            case 237: Pack(Lane.F64, k => { Double(0, k); Op(0x9A); }); return;
            case 239: Pack(Lane.F64, k => { Double(0, k); Op(0x9F); }); return;
            case >= 240 and <= 245: Pack(Lane.F64, k => { Double(0, k); Double(1, k); Op((byte)(0xA0 + op - 240)); }); return;
            case 246: Pack(Lane.F64, k => { Double(1, k); Double(0, k); Double(1, k); Double(0, k); Op(0x63); Op(0x1B); }); return;
            case 247: Pack(Lane.F64, k => { Double(1, k); Double(0, k); Double(0, k); Double(1, k); Op(0x63); Op(0x1B); }); return;
            case 248: Pack(Lane.I32, k => { Float(0, k); Misc(0); }); return;
            case 249: Pack(Lane.I32, k => { Float(0, k); Misc(1); }); return;
            case 250: Pack(Lane.F32, k => { Unsigned(0, 32, k); Op(0xB2); }); return;
            case 251: Pack(Lane.F32, k => { Unsigned(0, 32, k); Op(0xB3); }); return;
            case 252: Pack(Lane.I32, k => { if (k < 2) { Double(0, k); Misc(2); } else I32(0); }); return;
            case 253: Pack(Lane.I32, k => { if (k < 2) { Double(0, k); Misc(3); } else I32(0); }); return;
            case 254: Pack(Lane.F64, k => { Unsigned(0, 32, k); Op(0xB7); }); return;
            case 255: Pack(Lane.F64, k => { Unsigned(0, 32, k); Op(0xB8); }); return;
            default:
                throw new InvalidOperationException($"SIMD subopcode {op} has no scalar helper.");
        }
    }

    private static void CheckLane(byte lane, int lanes)
    {
        if (lane >= lanes)
            throw WasmReader.Invalid($"has a SIMD lane index {lane} out of range");
    }

    private void Replace(int k, byte lane, Action original)
    {
        if (k == lane)
            Get(2);
        else
            original();
    }

    private void Swizzle(int k)
    {
        Unsigned(1, 8, k);
        Set(_temp0);
        Word(0, 0);
        Get(_temp0);
        Op(0xAD);
        I64(8);
        Op(0x7E);
        Op(0x88);
        Word(0, 1);
        Get(_temp0);
        I32(8);
        Op(0x6B);
        Op(0xAD);
        I64(8);
        Op(0x7E);
        Op(0x88);
        Get(_temp0);
        I32(8);
        Op(0x49);
        Op(0x1B);
        Op(0xA7);
        I32(0xFF);
        Op(0x71);
        I32(0);
        Get(_temp0);
        I32(16);
        Op(0x49);
        Op(0x1B);
    }

    private void Abs(int bits, int k)
    {
        Integer(0, bits, k, true);
        Set(_temp0);
        I32(0);
        Get(_temp0);
        Op(0x6B);
        Get(_temp0);
        Get(_temp0);
        I32(0);
        Op(0x48);
        Op(0x1B);
    }

    private void AllTrue(int bits)
    {
        I32(0);
        for (var k = 0; k < 128 / bits; k++)
        {
            if (bits == 64)
            {
                Word(0, k);
                Op(0x50);
            }
            else
            {
                Unsigned(0, bits, k);
                Op(0x45);
            }
            Op(0x72);
        }
        Op(0x45);
    }

    private void Bitmask(int bits)
    {
        I32(0);
        for (var k = 0; k < 128 / bits; k++)
        {
            if (bits == 64)
            {
                Word(0, k);
                I64(63);
                Op(0x88);
                Op(0xA7);
            }
            else
            {
                Unsigned(0, bits, k);
                I32(bits - 1);
                Op(0x76);
            }
            if (k > 0)
            {
                I32(k);
                Op(0x74);
            }
            Op(0x72);
        }
    }

    // Lane k of the narrowing of the two vectors' lanes of the given width, each holding half
    // the result's lanes, as a signed i32.
    private void Narrowed(int bits, int k, int lanesPerInput)
    {
        if (bits == 32)
            Unsigned(k < lanesPerInput ? 0 : 1, 32, k % lanesPerInput);
        else
            Signed(k < lanesPerInput ? 0 : 1, bits, k % lanesPerInput);
    }

    private void AddSub(int bits, int variant)
    {
        var lane = bits == 8 ? Lane.I8 : Lane.I16;
        var max = (1 << bits) - 1;
        var signedMax = (1 << (bits - 1)) - 1;
        Pack(lane, k =>
        {
            var signed = variant is 1 or 4;
            Integer(0, bits, k, signed);
            Integer(1, bits, k, signed);
            Op(variant < 3 ? (byte)0x6A : (byte)0x6B);
            if (variant is 1 or 4)
                Clamp(-signedMax - 1, signedMax);
            else if (variant is 2 or 5)
                Clamp(0, max);
        });
    }

    private void MinMax(int bits, int variant)
    {
        var lane = bits == 8 ? Lane.I8 : bits == 16 ? Lane.I16 : Lane.I32;
        var signed = variant % 2 == 0;
        // min: a < b ? a : b; max: a > b ? a : b.
        byte relation = variant switch { 0 => 0x48, 1 => 0x49, 2 => 0x4A, _ => 0x4B };
        Pack(lane, k =>
        {
            Integer(0, bits, k, signed);
            Integer(1, bits, k, signed);
            Integer(0, bits, k, signed);
            Integer(1, bits, k, signed);
            Op(relation);
            Op(0x1B);
        });
    }

    private void Average(int bits) =>
        Pack(bits == 8 ? Lane.I8 : Lane.I16, k =>
        {
            Unsigned(0, bits, k);
            Unsigned(1, bits, k);
            Op(0x6A);
            I32(1);
            Op(0x6A);
            I32(1);
            Op(0x76);
        });

    private void ExtendedMultiply(Lane lane, int bits, int variant)
    {
        var offset = variant % 2 == 0 ? 0 : 64 / bits;
        var signed = variant < 2;
        Pack(lane, k =>
        {
            Integer(0, bits, k + offset, signed);
            Integer(1, bits, k + offset, signed);
            Op(0x6C);
        });
    }

    private void Clamp(int min, int max)
    {
        Set(_temp1);
        Get(_temp1);
        I32(min);
        Get(_temp1);
        I32(min);
        Op(0x4A);
        Op(0x1B);
        Set(_temp1);
        Get(_temp1);
        I32(max);
        Get(_temp1);
        I32(max);
        Op(0x48);
        Op(0x1B);
    }

    // The shift count, parameter 2, modulo the lane width.
    private void Count(int mask)
    {
        Get(2);
        I32(mask);
        Op(0x71);
    }

    private void Pack(Lane lane, Action<int> emitLane)
    {
        var bits = lane switch { Lane.I8 => 8, Lane.I16 => 16, Lane.I32 or Lane.F32 => 32, _ => 64 };
        var perWord = 64 / bits;
        for (var word = 0; word < 2; word++)
        {
            for (var index = 0; index < perWord; index++)
            {
                var k = word * perWord + index;
                emitLane(k);
                switch (lane)
                {
                    case Lane.I8:
                    case Lane.I16:
                        Op(0xAD);
                        I64((1L << bits) - 1);
                        Op(0x83);
                        break;
                    case Lane.I32:
                        Op(0xAD);
                        break;
                    case Lane.F32:
                        Op(0xBC);
                        Op(0xAD);
                        break;
                    case Lane.F64:
                        Op(0xBD);
                        break;
                }
                if (index > 0)
                {
                    I64(index * bits);
                    Op(0x86);
                    Op(0x84);
                }
            }
        }
    }

    private void Integer(int vector, int bits, int k, bool signed)
    {
        if (signed)
            Signed(vector, bits, k);
        else
            Unsigned(vector, bits, k);
    }

    // Lane k of the given width of a vector parameter, zero-extended to i32.
    private void Unsigned(int vector, int bits, int k)
    {
        var shift = k * bits % 64;
        Word(vector, k * bits / 64);
        if (shift > 0)
        {
            I64(shift);
            Op(0x88);
        }
        Op(0xA7);
        if (bits < 32)
        {
            I32((1 << bits) - 1);
            Op(0x71);
        }
    }

    // Lane k of the given width of a vector parameter, sign-extended to i32.
    private void Signed(int vector, int bits, int k)
    {
        if (bits == 32)
        {
            Unsigned(vector, bits, k);
            return;
        }
        var shift = k * bits % 64;
        Word(vector, k * bits / 64);
        var left = 64 - shift - bits;
        if (left > 0)
        {
            I64(left);
            Op(0x86);
        }
        I64(64 - bits);
        Op(0x87);
        Op(0xA7);
    }

    private void Float(int vector, int k)
    {
        Unsigned(vector, 32, k);
        Op(0xBE);
    }

    private void Double(int vector, int k)
    {
        Word(vector, k);
        Op(0xBF);
    }

    // One of a vector parameter's two i64 words.
    private void Word(int vector, int word) => Get((uint)(vector * 2 + word));

    private void Get(uint local) => _code.Byte(0x20).U32(local);

    private void Set(uint local) => _code.Byte(0x21).U32(local);

    private void I32(int value) => _code.Byte(0x41).S64(value);

    private void I64(long value) => _code.Byte(0x42).S64(value);

    private void F32Zero() => _code.Byte(0x43).Bytes([0, 0, 0, 0]);

    private void Misc(uint sub) => _code.Byte(0xFC).U32(sub);

    private void Op(byte op) => _code.Byte(op);
}
