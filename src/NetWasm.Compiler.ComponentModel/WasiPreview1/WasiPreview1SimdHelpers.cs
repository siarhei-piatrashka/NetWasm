// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;

namespace NetWasm.Compiler.ComponentModel.WasiPreview1;

// The operand and result shape of a fixed-width SIMD instruction, as letters: v is a v128,
// i an i32, l an i64, f an f32, d an f64 and a a memory address (i32). Result '-' is none.
internal readonly record struct WasiPreview1SimdShape(string Inputs, char Output, WasiPreview1SimdImmediate Immediate);

internal enum WasiPreview1SimdImmediate
{
    None,
    MemoryArgument,
    MemoryArgumentAndLane,
    Lane,
    Bytes16,
}

/// <summary>
/// Builds the scalar functions that stand in for fixed-width SIMD instructions on engines
/// without SIMD, such as the WAMR interpreter. A v128 is carried as two i64 halves, low
/// bytes first, so each function takes and returns those halves and computes lane by lane.
/// </summary>
internal static class WasiPreview1SimdHelpers
{
    public static WasiPreview1SimdShape Shape(uint op)
    {
        const WasiPreview1SimdImmediate none = WasiPreview1SimdImmediate.None;
        return op switch
        {
            <= 10 or 92 or 93 => new("a", 'v', WasiPreview1SimdImmediate.MemoryArgument),
            11 => new("av", '-', WasiPreview1SimdImmediate.MemoryArgument),
            12 => new("", 'v', WasiPreview1SimdImmediate.Bytes16),
            13 => new("vv", 'v', WasiPreview1SimdImmediate.Bytes16),
            14 => new("vv", 'v', none),
            15 or 16 or 17 => new("i", 'v', none),
            18 => new("l", 'v', none),
            19 => new("f", 'v', none),
            20 => new("d", 'v', none),
            21 or 22 or 24 or 25 or 27 => new("v", 'i', WasiPreview1SimdImmediate.Lane),
            23 or 26 or 28 => new("vi", 'v', WasiPreview1SimdImmediate.Lane),
            29 => new("v", 'l', WasiPreview1SimdImmediate.Lane),
            30 => new("vl", 'v', WasiPreview1SimdImmediate.Lane),
            31 => new("v", 'f', WasiPreview1SimdImmediate.Lane),
            32 => new("vf", 'v', WasiPreview1SimdImmediate.Lane),
            33 => new("v", 'd', WasiPreview1SimdImmediate.Lane),
            34 => new("vd", 'v', WasiPreview1SimdImmediate.Lane),
            >= 35 and <= 76 => new("vv", 'v', none),
            77 => new("v", 'v', none),
            >= 78 and <= 81 => new("vv", 'v', none),
            82 => new("vvv", 'v', none),
            83 => new("v", 'i', none),
            >= 84 and <= 87 => new("av", 'v', WasiPreview1SimdImmediate.MemoryArgumentAndLane),
            >= 88 and <= 91 => new("av", '-', WasiPreview1SimdImmediate.MemoryArgumentAndLane),
            94 or 95 or 96 or 97 or 98 => new("v", 'v', none),
            99 or 100 or 131 or 132 or 163 or 164 or 195 or 196 => new("v", 'i', none),
            101 or 102 or 133 or 134 => new("vv", 'v', none),
            >= 103 and <= 106 => new("v", 'v', none),
            >= 107 and <= 109 => new("vi", 'v', none),
            >= 110 and <= 115 => new("vv", 'v', none),
            116 or 117 => new("v", 'v', none),
            >= 118 and <= 121 => new("vv", 'v', none),
            122 => new("v", 'v', none),
            123 => new("vv", 'v', none),
            >= 124 and <= 129 => new("v", 'v', none),
            130 => new("vv", 'v', none),
            >= 135 and <= 138 => new("v", 'v', none),
            >= 139 and <= 141 => new("vi", 'v', none),
            >= 142 and <= 147 => new("vv", 'v', none),
            148 => new("v", 'v', none),
            >= 149 and <= 153 => new("vv", 'v', none),
            >= 155 and <= 159 => new("vv", 'v', none),
            160 or 161 => new("v", 'v', none),
            >= 167 and <= 170 => new("v", 'v', none),
            >= 171 and <= 173 => new("vi", 'v', none),
            174 or 177 => new("vv", 'v', none),
            >= 181 and <= 186 => new("vv", 'v', none),
            >= 188 and <= 191 => new("vv", 'v', none),
            192 or 193 => new("v", 'v', none),
            >= 199 and <= 202 => new("v", 'v', none),
            >= 203 and <= 205 => new("vi", 'v', none),
            206 or 209 => new("vv", 'v', none),
            >= 213 and <= 223 => new("vv", 'v', none),
            224 or 225 or 227 => new("v", 'v', none),
            >= 228 and <= 235 => new("vv", 'v', none),
            236 or 237 or 239 => new("v", 'v', none),
            >= 240 and <= 247 => new("vv", 'v', none),
            >= 248 and <= 255 => new("v", 'v', none),
            _ => throw WasiPreview1Reader.Invalid(
                $"module uses SIMD instruction 0xfd {op}, which WASI Preview 1 output cannot lower"),
        };
    }

    public static WasiPreview1FunctionType Signature(string inputs, char output)
    {
        var parameters = new List<byte>();
        foreach (var input in inputs)
        {
            Append(parameters, input);
        }
        var results = new List<byte>();
        if (output != '-')
        {
            Append(results, output);
        }
        return new([.. parameters], [.. results]);
    }

    public static WasiPreview1FunctionType SelectSignature() =>
        new([WasiPreview1ValueTypes.I64, WasiPreview1ValueTypes.I64, WasiPreview1ValueTypes.I64,
            WasiPreview1ValueTypes.I64, WasiPreview1ValueTypes.I32],
            [WasiPreview1ValueTypes.I64, WasiPreview1ValueTypes.I64]);

    // v128 select: (a.lo a.hi b.lo b.hi condition) -> a or b.
    public static byte[] SelectBody()
    {
        var e = new Emitter(5);
        e.Get(0).Get(2).Get(4).Op(0x1B).Set(e.R);
        e.Get(1).Get(3).Get(4).Op(0x1B).Set(e.R + 1);
        e.Get(e.R).Get(e.R + 1);
        return e.Finish();
    }

    public static byte[] Body(uint op, WasiPreview1SimdShape shape, uint offset, byte lane, byte[] bytes)
    {
        var parameterCount = Signature(shape.Inputs, shape.Output).Parameters.Length;
        var e = new Emitter(parameterCount);
        Build(e, op, offset, lane, bytes);
        if (shape.Output == 'v')
        {
            e.Get(e.R).Get(e.R + 1);
        }
        return e.Finish();
    }

    private static void Append(List<byte> types, char letter)
    {
        switch (letter)
        {
            case 'v':
                types.Add(WasiPreview1ValueTypes.I64);
                types.Add(WasiPreview1ValueTypes.I64);
                break;
            case 'i' or 'a':
                types.Add(WasiPreview1ValueTypes.I32);
                break;
            case 'l':
                types.Add(WasiPreview1ValueTypes.I64);
                break;
            case 'f':
                types.Add(WasiPreview1ValueTypes.F32);
                break;
            case 'd':
                types.Add(WasiPreview1ValueTypes.F64);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(letter));
        }
    }

    // Lanes read as: S sign-extended i32, U zero-extended i32, S64/U64 the same widened to
    // i64, F a float of the lane's width, and W the raw 64-bit word of a 64-bit lane.
    private enum Read
    {
        S,
        U,
        S64,
        U64,
        F,
        W,
    }

    private static void Build(Emitter e, uint op, uint offset, byte lane, byte[] bytes)
    {
        const int a = 0;
        const int b = 2;
        switch (op)
        {
            case 0:
                e.Get(0).Mem(0x29, offset).Set(e.R);
                e.Get(0).Mem(0x29, checked(offset + 8)).Set(e.R + 1);
                return;
            case >= 1 and <= 6:
            {
                e.Get(0).Mem(0x29, offset).Set(e.L);
                var source = op <= 2 ? 8 : op <= 4 ? 16 : 32;
                var signed = op % 2 == 1;
                Extend(e, e.L, source, signed, 0);
                return;
            }
            case 7:
                e.Get(0).Mem(0x2D, offset).Set(e.I);
                Splat(e, 8, e.I, false);
                return;
            case 8:
                e.Get(0).Mem(0x2F, offset).Set(e.I);
                Splat(e, 16, e.I, false);
                return;
            case 9:
                e.Get(0).Mem(0x28, offset).Set(e.I);
                Splat(e, 32, e.I, false);
                return;
            case 10:
                e.Get(0).Mem(0x29, offset).Tee(e.R).Set(e.R + 1);
                return;
            case 11:
                e.Get(0).Get(1).Mem(0x37, offset);
                e.Get(0).Get(2).Mem(0x37, checked(offset + 8));
                return;
            case 13:
                for (var index = 0; index < 16; index++)
                {
                    var source = bytes[index];
                    if (source >= 32)
                    {
                        throw WasiPreview1Reader.Invalid("module has an i8x16.shuffle lane index out of range");
                    }
                    e.Lane(source < 16 ? a : b, source % 16, 8, Read.U);
                    e.Put(index, 8);
                }
                return;
            case 14:
                for (var index = 0; index < 16; index++)
                {
                    e.Lane(b, index, 8, Read.U).Set(e.I);
                    e.Get(a).Get(a + 1).Get(e.I).I32(8).Op(0x49).Op(0x1B);
                    e.Get(e.I).I32(7).Op(0x71).I32(3).Op(0x74).Op(0xAD).Op(0x88).Op(0xA7).I32(0xFF).Op(0x71);
                    e.I32(0).Get(e.I).I32(16).Op(0x49).Op(0x1B);
                    e.Put(index, 8);
                }
                return;
            case 15:
                Splat(e, 8, 0, false);
                return;
            case 16:
                Splat(e, 16, 0, false);
                return;
            case 17:
                Splat(e, 32, 0, false);
                return;
            case 18:
                e.Get(0).Tee(e.R).Set(e.R + 1);
                return;
            case 19:
                Splat(e, 32, 0, true);
                return;
            case 20:
                e.Get(0).Op(0xBD).Tee(e.R).Set(e.R + 1);
                return;
            case 21:
                e.Lane(a, Lane(lane, 16), 8, Read.S);
                return;
            case 22:
                e.Lane(a, Lane(lane, 16), 8, Read.U);
                return;
            case 23:
                Replace(e, 8, Lane(lane, 16), false);
                return;
            case 24:
                e.Lane(a, Lane(lane, 8), 16, Read.S);
                return;
            case 25:
                e.Lane(a, Lane(lane, 8), 16, Read.U);
                return;
            case 26:
                Replace(e, 16, Lane(lane, 8), false);
                return;
            case 27:
                e.Lane(a, Lane(lane, 4), 32, Read.U);
                return;
            case 28:
                Replace(e, 32, Lane(lane, 4), false);
                return;
            case 29:
                e.Get(a + Lane(lane, 2));
                return;
            case 30:
                Replace(e, 64, Lane(lane, 2), false);
                return;
            case 31:
                e.Lane(a, Lane(lane, 4), 32, Read.F);
                return;
            case 32:
                Replace(e, 32, Lane(lane, 4), true);
                return;
            case 33:
                e.Lane(a, Lane(lane, 2), 64, Read.F);
                return;
            case 34:
                Replace(e, 64, Lane(lane, 2), true);
                return;
            case >= 35 and <= 64:
            {
                var shape = (int)(op - 35) / 10;
                var bits = 8 << shape;
                var comparison = (int)(op - 35) % 10;
                var unsigned = comparison is 0 or 1 || comparison % 2 == 1;
                Compare(e, bits, unsigned ? Read.U : Read.S, IntegerComparisons32[comparison]);
                return;
            }
            case >= 65 and <= 70:
                Compare(e, 32, Read.F, (byte)(0x5B + op - 65));
                return;
            case >= 71 and <= 76:
                Compare(e, 64, Read.F, (byte)(0x61 + op - 71));
                return;
            case 77:
                e.Get(a).I64(-1).Op(0x85).Set(e.R);
                e.Get(a + 1).I64(-1).Op(0x85).Set(e.R + 1);
                return;
            case 78:
                Words(e, word => e.Get(a + word).Get(b + word).Op(0x83));
                return;
            case 79:
                Words(e, word => e.Get(a + word).Get(b + word).I64(-1).Op(0x85).Op(0x83));
                return;
            case 80:
                Words(e, word => e.Get(a + word).Get(b + word).Op(0x84));
                return;
            case 81:
                Words(e, word => e.Get(a + word).Get(b + word).Op(0x85));
                return;
            case 82:
                Words(e, word => e.Get(a + word).Get(4 + word).Op(0x83)
                    .Get(b + word).Get(4 + word).I64(-1).Op(0x85).Op(0x83).Op(0x84));
                return;
            case 83:
                e.Get(a).Get(a + 1).Op(0x84).I64(0).Op(0x52);
                return;
            case >= 84 and <= 87:
            {
                var bits = 8 << (int)(op - 84);
                var target = Lane(lane, 128 / bits);
                for (var index = 0; index < 128 / bits; index++)
                {
                    if (index == target)
                    {
                        e.Get(0).Mem(bits switch { 8 => 0x2D, 16 => 0x2F, 32 => 0x28, _ => 0x29 }, offset);
                    }
                    else
                    {
                        e.Lane(1, index, bits, bits == 64 ? Read.W : Read.U);
                    }
                    e.Put(index, bits);
                }
                return;
            }
            case >= 88 and <= 91:
            {
                var bits = 8 << (int)(op - 88);
                e.Get(0);
                e.Lane(1, Lane(lane, 128 / bits), bits, bits == 64 ? Read.W : Read.U);
                e.Mem(bits switch { 8 => 0x3A, 16 => 0x3B, 32 => 0x36, _ => 0x37 }, offset);
                return;
            }
            case 92:
                e.Get(0).Mem(0x35, offset).Set(e.R);
                return;
            case 93:
                e.Get(0).Mem(0x29, offset).Set(e.R);
                return;
            case 94:
                for (var index = 0; index < 2; index++)
                {
                    e.Lane(a, index, 64, Read.F).Op(0xB6);
                    e.Put(index, 32, true);
                }
                return;
            case 95:
                for (var index = 0; index < 2; index++)
                {
                    e.Lane(a, index, 32, Read.F).Op(0xBB);
                    e.Put(index, 64, true);
                }
                return;
            case 96 or 128 or 160:
            {
                var bits = 8 << (int)((op - 96) / 32);
                Lanes(e, bits, index => Abs(e, bits, index));
                return;
            }
            case 97 or 129 or 161:
            {
                var bits = 8 << (int)((op - 97) / 32);
                Lanes(e, bits, index => e.I32(0).Lane(a, index, bits, Read.U).Op(0x6B));
                return;
            }
            case 98:
                Lanes(e, 8, index => e.Lane(a, index, 8, Read.U).Op(0x69));
                return;
            case 99 or 131 or 163 or 195:
            {
                var bits = op switch { 99 => 8, 131 => 16, 163 => 32, _ => 64 };
                e.I32(1);
                for (var index = 0; index < 128 / bits; index++)
                {
                    if (bits == 64)
                    {
                        e.Get(a + index).Op(0x50).Op(0x45);
                    }
                    else
                    {
                        e.Lane(a, index, bits, Read.U).Op(0x45).Op(0x45);
                    }
                    e.Op(0x71);
                }
                return;
            }
            case 100 or 132 or 164 or 196:
            {
                var bits = op switch { 100 => 8, 132 => 16, 164 => 32, _ => 64 };
                e.I32(0);
                for (var index = 0; index < 128 / bits; index++)
                {
                    if (bits == 64)
                    {
                        e.Get(a + index).I64(63).Op(0x88).Op(0xA7);
                    }
                    else
                    {
                        e.Lane(a, index, bits, Read.U).I32(bits - 1).Op(0x76);
                    }
                    if (index > 0)
                    {
                        e.I32(index).Op(0x74);
                    }
                    e.Op(0x72);
                }
                return;
            }
            case 101 or 102 or 133 or 134:
            {
                var source = op <= 102 ? 16 : 32;
                var target = source / 2;
                var unsigned = op is 102 or 134;
                var (low, high) = unsigned ? (0, (1 << target) - 1) : (-(1 << (target - 1)), (1 << (target - 1)) - 1);
                var count = 128 / source;
                for (var index = 0; index < count * 2; index++)
                {
                    e.Lane(index < count ? a : b, index % count, source, Read.S);
                    Clamp(e, low, high);
                    e.Put(index, target);
                }
                return;
            }
            case >= 103 and <= 106:
                FloatUnary(e, 32, (byte)(0x8D + op - 103));
                return;
            case 116:
                FloatUnary(e, 64, 0x9B);
                return;
            case 117:
                FloatUnary(e, 64, 0x9C);
                return;
            case 122:
                FloatUnary(e, 64, 0x9D);
                return;
            case 148:
                FloatUnary(e, 64, 0x9E);
                return;
            case >= 107 and <= 109:
                Shift(e, 8, (int)(op - 107));
                return;
            case >= 139 and <= 141:
                Shift(e, 16, (int)(op - 139));
                return;
            case >= 171 and <= 173:
                Shift(e, 32, (int)(op - 171));
                return;
            case >= 203 and <= 205:
                for (var index = 0; index < 2; index++)
                {
                    e.Get(a + index).Get(2).I32(63).Op(0x71).Op(0xAD).Op((byte)(0x86 + op - 203)).Set(e.R + index);
                }
                return;
            case 110 or 142 or 174:
                Binary(e, op == 110 ? 8 : op == 142 ? 16 : 32, Read.U, 0x6A);
                return;
            case 113 or 145 or 177:
                Binary(e, op == 113 ? 8 : op == 145 ? 16 : 32, Read.U, 0x6B);
                return;
            case 149 or 181:
                Binary(e, op == 149 ? 16 : 32, Read.U, 0x6C);
                return;
            case 206 or 209 or 213:
                for (var index = 0; index < 2; index++)
                {
                    e.Get(a + index).Get(b + index).Op(op switch { 206 => 0x7C, 209 => 0x7D, _ => 0x7E }).Set(e.R + index);
                }
                return;
            case 111 or 112 or 114 or 115 or 143 or 144 or 146 or 147:
            {
                var bits = op <= 115 ? 8 : 16;
                var kind = (int)(op <= 115 ? op - 111 : op - 143);
                var unsigned = kind is 1 or 4;
                var (low, high) = unsigned ? (0, (1 << bits) - 1) : (-(1 << (bits - 1)), (1 << (bits - 1)) - 1);
                Lanes(e, bits, index =>
                {
                    e.Lane(a, index, bits, unsigned ? Read.U : Read.S);
                    e.Lane(b, index, bits, unsigned ? Read.U : Read.S);
                    e.Op(kind <= 1 ? (byte)0x6A : (byte)0x6B);
                    Clamp(e, low, high);
                });
                return;
            }
            case >= 118 and <= 121:
                MinMax(e, 8, (int)(op - 118));
                return;
            case >= 150 and <= 153:
                MinMax(e, 16, (int)(op - 150));
                return;
            case >= 182 and <= 185:
                MinMax(e, 32, (int)(op - 182));
                return;
            case 123 or 155:
            {
                var bits = op == 123 ? 8 : 16;
                Lanes(e, bits, index => e.Lane(a, index, bits, Read.U).Lane(b, index, bits, Read.U)
                    .Op(0x6A).I32(1).Op(0x6A).I32(1).Op(0x76));
                return;
            }
            case >= 124 and <= 127:
            {
                var source = op <= 125 ? 8 : 16;
                var mode = op % 2 == 0 ? Read.S : Read.U;
                Lanes(e, source * 2, index => e.Lane(a, index * 2, source, mode)
                    .Lane(a, index * 2 + 1, source, mode).Op(0x6A));
                return;
            }
            case 130:
                Lanes(e, 16, index =>
                {
                    e.Lane(a, index, 16, Read.S).Lane(b, index, 16, Read.S).Op(0x6C)
                        .I32(0x4000).Op(0x6A).I32(15).Op(0x75);
                    Clamp(e, short.MinValue, short.MaxValue);
                });
                return;
            case >= 135 and <= 138:
                Extend(e, a, 8, op is 135 or 136, op is 136 or 138 ? 8 : 0);
                return;
            case >= 167 and <= 170:
                Extend(e, a, 16, op is 167 or 168, op is 168 or 170 ? 4 : 0);
                return;
            case >= 199 and <= 202:
                Extend(e, a, 32, op is 199 or 200, op is 200 or 202 ? 2 : 0);
                return;
            case >= 156 and <= 159:
                ExtendedMultiply(e, 8, op is 156 or 157, op is 157 or 159);
                return;
            case >= 188 and <= 191:
                ExtendedMultiply(e, 16, op is 188 or 189, op is 189 or 191);
                return;
            case >= 220 and <= 223:
                ExtendedMultiply(e, 32, op is 220 or 221, op is 221 or 223);
                return;
            case 186:
                Lanes(e, 32, index => e.Lane(a, index * 2, 16, Read.S).Lane(b, index * 2, 16, Read.S).Op(0x6C)
                    .Lane(a, index * 2 + 1, 16, Read.S).Lane(b, index * 2 + 1, 16, Read.S).Op(0x6C).Op(0x6A));
                return;
            case 192:
                for (var index = 0; index < 2; index++)
                {
                    e.I64(0).Get(a + index).Op(0x7D).Get(a + index).Get(a + index).I64(0).Op(0x53).Op(0x1B).Set(e.R + index);
                }
                return;
            case 193:
                for (var index = 0; index < 2; index++)
                {
                    e.I64(0).Get(a + index).Op(0x7D).Set(e.R + index);
                }
                return;
            case >= 214 and <= 219:
            {
                byte[] comparisons = [0x51, 0x52, 0x53, 0x55, 0x57, 0x59];
                Compare(e, 64, Read.W, comparisons[op - 214]);
                return;
            }
            case 224:
                FloatUnary(e, 32, 0x8B);
                return;
            case 225:
                FloatUnary(e, 32, 0x8C);
                return;
            case 227:
                FloatUnary(e, 32, 0x91);
                return;
            case >= 228 and <= 233:
                FloatBinary(e, 32, (byte)(0x92 + op - 228));
                return;
            case 234 or 235:
                PseudoMinMax(e, 32, op == 235);
                return;
            case 236:
                FloatUnary(e, 64, 0x99);
                return;
            case 237:
                FloatUnary(e, 64, 0x9A);
                return;
            case 239:
                FloatUnary(e, 64, 0x9F);
                return;
            case >= 240 and <= 245:
                FloatBinary(e, 64, (byte)(0xA0 + op - 240));
                return;
            case 246 or 247:
                PseudoMinMax(e, 64, op == 247);
                return;
            case 248 or 249:
                Lanes(e, 32, index => e.Lane(a, index, 32, Read.F).Prefixed(0xFC, op - 248));
                return;
            case 250 or 251:
                for (var index = 0; index < 4; index++)
                {
                    e.Lane(a, index, 32, Read.U).Op((byte)(0xB2 + op - 250));
                    e.Put(index, 32, true);
                }
                return;
            case 252 or 253:
                for (var index = 0; index < 2; index++)
                {
                    e.Lane(a, index, 64, Read.F).Prefixed(0xFC, 2 + op - 252);
                    e.Put(index, 32);
                }
                return;
            case 254 or 255:
                for (var index = 0; index < 2; index++)
                {
                    e.Lane(a, index, 32, Read.U).Op((byte)(0xB7 + op - 254));
                    e.Put(index, 64, true);
                }
                return;
            default:
                throw WasiPreview1Reader.Invalid(
                    $"module uses SIMD instruction 0xfd {op}, which WASI Preview 1 output cannot lower");
        }
    }

    private static readonly byte[] IntegerComparisons32 =
        [0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F];

    private static int Lane(byte lane, int count) =>
        lane < count ? lane : throw WasiPreview1Reader.Invalid("module has a SIMD lane index out of range");

    private static void Lanes(Emitter e, int bits, Action<int> lane)
    {
        for (var index = 0; index < 128 / bits; index++)
        {
            lane(index);
            e.Put(index, bits);
        }
    }

    private static void Words(Emitter e, Action<int> word)
    {
        for (var index = 0; index < 2; index++)
        {
            word(index);
            e.Set(e.R + index);
        }
    }

    private static void Splat(Emitter e, int bits, int local, bool isFloat)
    {
        for (var index = 0; index < 128 / bits; index++)
        {
            e.Get(local);
            e.Put(index, bits, isFloat);
        }
    }

    // The input vector is in locals 0 and 1 and the new lane value in local 2.
    private static void Replace(Emitter e, int bits, int target, bool isFloat)
    {
        for (var index = 0; index < 128 / bits; index++)
        {
            if (index == target)
            {
                e.Get(2);
                e.Put(index, bits, isFloat);
            }
            else
            {
                e.Lane(0, index, bits, bits == 64 ? Read.W : Read.U);
                e.Put(index, bits);
            }
        }
    }

    // Widens lanes first..first+count of the vector at source to twice their width.
    private static void Extend(Emitter e, int source, int bits, bool signed, int first)
    {
        var target = bits * 2;
        for (var index = 0; index < 128 / target; index++)
        {
            e.Lane(source, first + index, bits, target == 64 ? (signed ? Read.S64 : Read.U64) : signed ? Read.S : Read.U);
            e.Put(index, target);
        }
    }

    private static void ExtendedMultiply(Emitter e, int bits, bool signed, bool high)
    {
        var target = bits * 2;
        var count = 128 / target;
        var first = high ? count : 0;
        var mode = target == 64 ? (signed ? Read.S64 : Read.U64) : signed ? Read.S : Read.U;
        for (var index = 0; index < count; index++)
        {
            e.Lane(0, first + index, bits, mode).Lane(2, first + index, bits, mode).Op(target == 64 ? (byte)0x7E : (byte)0x6C);
            e.Put(index, target);
        }
    }

    private static void Compare(Emitter e, int bits, Read mode, byte comparison)
    {
        for (var index = 0; index < 128 / bits; index++)
        {
            if (bits == 64)
            {
                e.I64(0).Lane(0, index, 64, mode).Lane(2, index, 64, mode).Op(comparison).Op(0xAD).Op(0x7D);
            }
            else
            {
                e.I32(0).Lane(0, index, bits, mode).Lane(2, index, bits, mode).Op(comparison).Op(0x6B);
            }
            e.Put(index, bits);
        }
    }

    private static void Binary(Emitter e, int bits, Read mode, byte operation) =>
        Lanes(e, bits, index => e.Lane(0, index, bits, mode).Lane(2, index, bits, mode).Op(operation));

    private static void Abs(Emitter e, int bits, int index)
    {
        e.Lane(0, index, bits, Read.S).Set(e.I);
        e.I32(0).Get(e.I).Op(0x6B).Get(e.I).Get(e.I).I32(0).Op(0x48).Op(0x1B);
    }

    private static void Shift(Emitter e, int bits, int kind)
    {
        var mode = kind == 1 ? Read.S : Read.U;
        Lanes(e, bits, index => e.Lane(0, index, bits, mode).Get(2).I32(bits - 1).Op(0x71).Op((byte)(0x74 + kind)));
    }

    private static void MinMax(Emitter e, int bits, int kind)
    {
        var unsigned = kind % 2 == 1;
        var maximum = kind >= 2;
        var mode = unsigned ? Read.U : Read.S;
        Lanes(e, bits, index =>
        {
            e.Lane(0, index, bits, mode).Set(e.I);
            e.Lane(2, index, bits, mode).Set(e.I + 1);
            byte comparison = (maximum, unsigned) switch
            {
                (false, false) => 0x48,
                (false, true) => 0x49,
                (true, false) => 0x4A,
                (true, true) => 0x4B,
            };
            e.Get(e.I).Get(e.I + 1).Get(e.I).Get(e.I + 1).Op(comparison).Op(0x1B);
        });
    }

    // Clamps the i32 on the stack to [low, high].
    private static void Clamp(Emitter e, int low, int high)
    {
        e.Set(e.I + 2);
        e.I32(low).Get(e.I + 2).Get(e.I + 2).I32(low).Op(0x48).Op(0x1B).Set(e.I + 2);
        e.I32(high).Get(e.I + 2).Get(e.I + 2).I32(high).Op(0x4A).Op(0x1B);
    }

    private static void FloatUnary(Emitter e, int bits, byte operation)
    {
        for (var index = 0; index < 128 / bits; index++)
        {
            e.Lane(0, index, bits, Read.F).Op(operation);
            e.Put(index, bits, true);
        }
    }

    private static void FloatBinary(Emitter e, int bits, byte operation)
    {
        for (var index = 0; index < 128 / bits; index++)
        {
            e.Lane(0, index, bits, Read.F).Lane(2, index, bits, Read.F).Op(operation);
            e.Put(index, bits, true);
        }
    }

    // pmin is b < a ? b : a and pmax is a < b ? b : a.
    private static void PseudoMinMax(Emitter e, int bits, bool maximum)
    {
        var left = bits == 32 ? e.F : e.D;
        var right = left + 1;
        var lessThan = bits == 32 ? (byte)0x5D : (byte)0x63;
        for (var index = 0; index < 128 / bits; index++)
        {
            e.Lane(0, index, bits, Read.F).Set(left);
            e.Lane(2, index, bits, Read.F).Set(right);
            e.Get(right).Get(left);
            if (maximum)
            {
                e.Get(left).Get(right);
            }
            else
            {
                e.Get(right).Get(left);
            }
            e.Op(lessThan).Op(0x1B);
            e.Put(index, bits, true);
        }
    }

    // Writes a helper body: its extra locals, its code and the final end. Locals after the
    // parameters are R (two i64 result halves), I (four i32), L (four i64), F (two f32) and
    // D (two f64).
    private sealed class Emitter(int parameters)
    {
        private readonly WasiPreview1Writer _code = new();

        public int R { get; } = parameters;

        public int I => R + 2;

        public int L => R + 6;

        public int F => R + 10;

        public int D => R + 12;

        public Emitter Op(byte opcode)
        {
            _code.Byte(opcode);
            return this;
        }

        public Emitter Prefixed(byte prefix, uint opcode)
        {
            _code.Byte(prefix).U32(opcode);
            return this;
        }

        public Emitter Get(int local)
        {
            _code.Byte(0x20).U32((uint)local);
            return this;
        }

        public Emitter Set(int local)
        {
            _code.Byte(0x21).U32((uint)local);
            return this;
        }

        public Emitter Tee(int local)
        {
            _code.Byte(0x22).U32((uint)local);
            return this;
        }

        public Emitter I32(int value)
        {
            _code.Byte(0x41).S64(value);
            return this;
        }

        public Emitter I64(long value)
        {
            _code.Byte(0x42).S64(value);
            return this;
        }

        public Emitter Mem(byte opcode, uint offset)
        {
            _code.Byte(opcode).U32(0).U32(offset);
            return this;
        }

        public Emitter Lane(int low, int lane, int bits, Read mode)
        {
            if (bits == 64)
            {
                Get(low + lane);
                if (mode == Read.F)
                {
                    Op(0xBF);
                }
                return this;
            }
            var position = lane * bits;
            Get(low + position / 64);
            if (position % 64 != 0)
            {
                I64(position % 64).Op(0x88);
            }
            Op(0xA7);
            var signed = mode is Read.S or Read.S64;
            if (bits == 8)
            {
                _ = signed ? Op(0xC0) : I32(0xFF).Op(0x71);
            }
            else if (bits == 16)
            {
                _ = signed ? Op(0xC1) : I32(0xFFFF).Op(0x71);
            }
            if (mode == Read.F)
            {
                Op(0xBE);
            }
            else if (mode == Read.S64)
            {
                Op(0xAC);
            }
            else if (mode == Read.U64)
            {
                Op(0xAD);
            }
            return this;
        }

        // Stores the value on the stack, an i32 or f32 for lanes up to 32 bits and an i64 or
        // f64 for 64-bit lanes, into the result lane.
        public Emitter Put(int lane, int bits, bool isFloat = false)
        {
            if (bits == 64)
            {
                if (isFloat)
                {
                    Op(0xBD);
                }
                return Set(R + lane);
            }
            if (isFloat)
            {
                Op(0xBC);
            }
            Op(0xAD);
            if (bits < 32)
            {
                I64((1L << bits) - 1).Op(0x83);
            }
            var position = lane * bits;
            if (position % 64 != 0)
            {
                I64(position % 64).Op(0x86);
            }
            var word = R + position / 64;
            return Get(word).Op(0x84).Set(word);
        }

        public byte[] Finish()
        {
            var body = new WasiPreview1Writer();
            body.U32(5)
                .U32(2).Byte(WasiPreview1ValueTypes.I64)
                .U32(4).Byte(WasiPreview1ValueTypes.I32)
                .U32(4).Byte(WasiPreview1ValueTypes.I64)
                .U32(2).Byte(WasiPreview1ValueTypes.F32)
                .U32(2).Byte(WasiPreview1ValueTypes.F64);
            body.Append(_code).Byte(0x0B);
            return body.ToArray();
        }
    }
}
