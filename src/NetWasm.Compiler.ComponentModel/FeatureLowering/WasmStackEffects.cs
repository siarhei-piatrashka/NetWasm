// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System.Collections.Generic;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

/// <summary>
/// The operand-stack effect of an instruction that neither opens a block nor ends its sequence:
/// how many values it pops and the types it pushes. Types are those of the module as written,
/// before any lowering changes them.
/// </summary>
internal sealed class WasmStackEffects(
    WasmLoweringModule module, IReadOnlyList<WasmFunctionType> types, IReadOnlyList<WasmValType> locals)
{
    private static readonly WasmValType[] None = [];
    private static readonly WasmValType[] I32 = [WasmValType.I32];
    private static readonly WasmValType[] I64 = [WasmValType.I64];
    private static readonly WasmValType[] F32 = [WasmValType.F32];
    private static readonly WasmValType[] F64 = [WasmValType.F64];
    private static readonly WasmValType[] V128 = [WasmValType.V128];
    private static readonly WasmValType[] Reference = [WasmValType.FuncRef];

    public IReadOnlyList<WasmFunctionType> Types { get; } = types;

    // Instructions after which the rest of their sequence is unreachable.
    public static bool Ends(int op) => op is 0x00 or 0x08 or 0x09 or 0x0A or 0x0C or 0x0E or 0x0F or 0x12 or 0x13 or 0x15;

    public (List<WasmValType> Parameters, List<WasmValType> Results) Block(WasmBlockType type) =>
        type.Kind switch
        {
            WasmBlockTypeKind.Empty => ([], []),
            WasmBlockTypeKind.Value => ([], [type.Value]),
            _ => (Types[(int)type.Index].Parameters, Types[(int)type.Index].Results),
        };

    // The effect of a leaf instruction other than drop and the selects, whose effect depends on
    // the stack.
    public (int Pops, IReadOnlyList<WasmValType> Pushes) Of(WasmInstruction instruction, IReadOnlyList<WasmValType> stack)
    {
        var op = instruction.Op;
        switch (op)
        {
            case 0x01:
                return (0, None);
            case 0x0D:
                return (1, None);
            case 0xD5:
                return (0, None);
            case 0xD6:
                return (1, None);
            case 0x10:
            case 0x12:
                {
                    var type = Types[(int)module.FunctionTypes[(int)instruction.Index]];
                    return (type.Parameters.Count, type.Results);
                }
            case 0x11:
            case 0x13:
            case 0x14:
            case 0x15:
                {
                    var type = Types[(int)instruction.Index];
                    return (type.Parameters.Count + 1, type.Results);
                }
            case 0x08:
                return (Types[(int)module.TagTypes[(int)instruction.Index]].Parameters.Count, None);
            case 0x0A:
                return (1, None);
            case 0x20:
                return (0, [locals[(int)instruction.Index]]);
            case 0x21:
                return (1, None);
            case 0x22:
                return (1, [locals[(int)instruction.Index]]);
            case 0x23:
                return (0, [module.GlobalTypes[(int)instruction.Index]]);
            case 0x24:
                return (1, None);
            case 0x25:
                return (1, [module.TableTypes[(int)instruction.Index]]);
            case 0x26:
                return (2, None);
            case 0x28: case 0x2C: case 0x2D: case 0x2E: case 0x2F:
                return (1, I32);
            case 0x29: case 0x30: case 0x31: case 0x32: case 0x33: case 0x34: case 0x35:
                return (1, I64);
            case 0x2A:
                return (1, F32);
            case 0x2B:
                return (1, F64);
            case >= 0x36 and <= 0x3E:
                return (2, None);
            case 0x3F:
                return (0, Address(module.MemoryIs64[(int)instruction.Index]));
            case 0x40:
                return (1, Address(module.MemoryIs64[(int)instruction.Index]));
            case 0x41:
                return (0, I32);
            case 0x42:
                return (0, I64);
            case 0x43:
                return (0, F32);
            case 0x44:
                return (0, F64);
            case 0x45: case 0x50:
                return (1, I32);
            case >= 0x46 and <= 0x4F: case >= 0x51 and <= 0x66:
                return (2, I32);
            case >= 0x67 and <= 0x69:
                return (1, I32);
            case >= 0x6A and <= 0x78:
                return (2, I32);
            case >= 0x79 and <= 0x7B:
                return (1, I64);
            case >= 0x7C and <= 0x8A:
                return (2, I64);
            case >= 0x8B and <= 0x91:
                return (1, F32);
            case >= 0x92 and <= 0x98:
                return (2, F32);
            case >= 0x99 and <= 0x9F:
                return (1, F64);
            case >= 0xA0 and <= 0xA6:
                return (2, F64);
            case >= 0xA7 and <= 0xAB: case 0xBC: case 0xC0: case 0xC1:
                return (1, I32);
            case >= 0xAC and <= 0xB1: case 0xBD: case >= 0xC2 and <= 0xC4:
                return (1, I64);
            case >= 0xB2 and <= 0xB6: case 0xBE:
                return (1, F32);
            case >= 0xB7 and <= 0xBB: case 0xBF:
                return (1, F64);
            case 0xD0: case 0xD2:
                return (0, Reference);
            case 0xD1: case 0xD3:
                return (op == 0xD1 ? 1 : 2, I32);
            case 0xD4:
                return (1, [stack.Count > 0 ? stack[^1] : WasmValType.FuncRef]);
        }
        if (op is >= WasmInstruction.Misc and <= (WasmInstruction.Misc | 0xFFFF))
        {
            return (op & 0xFFFF) switch
            {
                <= 3 => (1, I32),
                <= 7 => (1, I64),
                8 or 10 or 11 or 12 or 14 or 17 => (3, None),
                9 or 13 => (0, None),
                15 => (2, Address(module.TableIs64[(int)instruction.Index])),
                _ => (0, Address(module.TableIs64[(int)instruction.Index])),
            };
        }
        if (instruction.IsSimd)
        {
            var signature = WasmSimdOperations.Signature((uint)instruction.SimdOp)!.Value;
            var pushes = signature.Outputs switch
            {
                "" => None,
                "v" => V128,
                "i" => I32,
                "l" => I64,
                "f" => F32,
                _ => F64,
            };
            return (signature.Inputs.Length, pushes);
        }
        throw WasmReader.Invalid($"has instruction 0x{op:x} where feature lowering cannot type it");
    }

    private static WasmValType[] Address(bool is64) => is64 ? I64 : I32;
}
