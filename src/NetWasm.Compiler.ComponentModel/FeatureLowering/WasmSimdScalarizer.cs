// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

/// <summary>
/// Removes every SIMD instruction and v128 value from a core module. A v128 becomes two i64
/// values, its low and high eight bytes, wherever it is held: on the operand stack, in locals,
/// globals, parameters and results. Loads and stores become i64 loads and stores, and every
/// other SIMD instruction a call to a generated function that computes it lane by lane.
/// </summary>
internal sealed class WasmSimdScalarizer
{
    private readonly WasmLoweringModule _module;
    private readonly List<WasmFunctionType> _originalTypes;
    // A defined v128 global's index, and the index of the global that holds its high half.
    private readonly Dictionary<uint, uint> _highGlobals = [];
    private readonly Dictionary<string, uint> _helpers = [];
    private readonly List<WasmFunctionBody> _helperBodies = [];
    private uint _pairType;

    private WasmSimdScalarizer(WasmLoweringModule module)
    {
        _module = module;
        _originalTypes = module.Types
            .Select(type => new WasmFunctionType([.. type.Parameters], [.. type.Results]))
            .ToList();
    }

    public static bool Apply(WasmLoweringModule module, ISet<int> changedFunctions, out bool typesChanged, out bool globalsChanged)
    {
        var scalarizer = new WasmSimdScalarizer(module);
        return scalarizer.Run(changedFunctions, out typesChanged, out globalsChanged);
    }

    private bool Run(ISet<int> changedFunctions, out bool typesChanged, out bool globalsChanged)
    {
        CheckBoundary();
        var originalGlobalTypes = _module.GlobalTypes.ToList();
        typesChanged = ExpandTypes();
        globalsChanged = SplitGlobals();
        var changed = typesChanged || globalsChanged;
        for (var body = 0; body < _module.Bodies.Count; body++)
        {
            var index = _module.ImportedFunctions + body;
            if (RewriteFunction(index, _module.Bodies[body], originalGlobalTypes))
            {
                changedFunctions.Add(index);
                changed = true;
            }
        }
        foreach (var helper in _helperBodies)
            _module.Bodies.Add(helper);
        if (_module.Types.Count != _originalTypes.Count)
            typesChanged = true;
        return changed;
    }

    public bool AddsFunctions => _helperBodies.Count > 0;

    private uint PairType()
    {
        if (_pairType == 0 && !_pairTypeSet)
        {
            _pairType = _module.AddType(new([], [WasmValType.I64, WasmValType.I64]));
            _pairTypeSet = true;
        }
        return _pairType;
    }

    private bool _pairTypeSet;

    private void CheckBoundary()
    {
        var function = 0;
        foreach (var import in _module.Imports)
        {
            if (import.Kind == 0)
            {
                if (_module.FunctionType((uint)function).Mentions(type => type.IsV128))
                    throw Unsupported($"imports {import.Module}.{import.Name}, a function whose signature has v128");
                function++;
            }
            else if (import.Kind == 3 && new WasmReader(import.Descriptor).ValType().IsV128)
                throw Unsupported($"imports {import.Module}.{import.Name}, a v128 global");
            else if (import.Kind == 4)
            {
                var reader = new WasmReader(import.Descriptor);
                reader.Byte();
                if (_module.Types[(int)reader.U32()].Mentions(type => type.IsV128))
                    throw Unsupported($"imports {import.Module}.{import.Name}, a tag with a v128 value");
            }
        }
        foreach (var export in _module.Exports)
        {
            if ((export.Kind == 0 && _module.FunctionType(export.Index).Mentions(type => type.IsV128)) ||
                (export.Kind == 3 && _module.GlobalTypes[(int)export.Index].IsV128))
                throw Unsupported($"exports {export.Name}, whose type has v128");
        }
    }

    private bool ExpandTypes()
    {
        var changed = false;
        foreach (var type in _module.Types)
        {
            if (!type.Mentions(value => value.IsV128))
                continue;
            Expand(type.Parameters);
            Expand(type.Results);
            changed = true;
        }
        return changed;
    }

    private static void Expand(List<WasmValType> types)
    {
        for (var index = types.Count - 1; index >= 0; index--)
        {
            if (!types[index].IsV128)
                continue;
            types[index] = WasmValType.I64;
            types.Insert(index + 1, WasmValType.I64);
        }
    }

    private bool SplitGlobals()
    {
        var definedCount = _module.Globals.Count;
        for (var defined = 0; defined < definedCount; defined++)
        {
            var global = _module.Globals[defined];
            if (!global.Type.IsV128)
                continue;
            var reader = new WasmReader(global.Initializer);
            var constant = WasmInstruction.Read(reader);
            if (constant.Op != (WasmInstruction.Simd | 12) || WasmInstruction.Read(reader).Op != 0x0B)
                throw Unsupported("has a v128 global whose initializer is not a v128.const");
            var index = (uint)(_module.ImportedGlobals + defined);
            global.Type = WasmValType.I64;
            global.Initializer = new WasmWriter().Byte(0x42).S64(BitConverter.ToInt64(constant.Bytes16!, 0)).Byte(0x0B).ToArray();
            _module.GlobalTypes[(int)index] = WasmValType.I64;
            var high = new WasmGlobalDefinition(
                WasmValType.I64,
                global.Mutable,
                new WasmWriter().Byte(0x42).S64(BitConverter.ToInt64(constant.Bytes16!, 8)).Byte(0x0B).ToArray());
            _module.Globals.Add(high);
            _module.GlobalTypes.Add(WasmValType.I64);
            _highGlobals[index] = (uint)(_module.GlobalTypes.Count - 1);
        }
        return _highGlobals.Count > 0;
    }

    private bool RewriteFunction(int index, WasmFunctionBody body, List<WasmValType> originalGlobalTypes)
    {
        var type = _originalTypes[(int)_module.FunctionTypes[index]];
        var originalLocals = type.Parameters.Concat(body.Locals).ToList();
        var rewriter = new FunctionRewriter(this, originalLocals, type.Parameters.Count, originalGlobalTypes);
        if (!rewriter.MayNeedRewrite(body))
            return false;
        var tree = WasmCodeTree.Parse(body.Bytes, body.CodeStart);
        var lowered = rewriter.Rewrite(tree, [], type.Results.Count);
        if (!rewriter.Changed)
            return false;
        var locals = rewriter.DeclaredLocals();
        body.Locals = locals;
        var code = WasmCodeTree.Encode(lowered);
        body.Bytes = WasmLoweringModule.EncodeBody(locals, code);
        body.CodeStart = body.Bytes.Length - code.Length;
        body.Changed = true;
        return true;
    }

    private uint Helper(int op, byte lane, byte[]? mask)
    {
        var key = op switch
        {
            13 => $"13:{Convert.ToHexString(mask!)}",
            >= 21 and <= 34 => $"{op}:{lane}",
            _ => op.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (_helpers.TryGetValue(key, out var existing))
            return existing;
        var signature = WasmSimdOperations.Signature((uint)op)!.Value;
        var typeIndex = _module.AddType(new(
            WasmSimdHelperBuilder.Flatten(signature.Inputs, false),
            WasmSimdHelperBuilder.Flatten(signature.Outputs, false)));
        var function = (uint)_module.FunctionTypes.Count;
        _module.FunctionTypes.Add(typeIndex);
        var locals = WasmSimdHelperBuilder.Locals.ToList();
        var code = WasmSimdHelperBuilder.Build(op, lane, mask);
        var bytes = WasmLoweringModule.EncodeBody(locals, code);
        _helperBodies.Add(new(locals, bytes, bytes.Length - code.Length)
        {
            Changed = true,
        });
        _helpers[key] = function;
        return function;
    }

    private static Compiler.Core.CompilerException Unsupported(string message) =>
        ComponentException.Invalid("NetWasmNoSimd cannot remove SIMD: the core module " + message + ".");

    private sealed class FunctionRewriter
    {
        private readonly WasmSimdScalarizer _owner;
        private readonly List<WasmValType> _originalLocals;
        private readonly List<WasmValType> _originalGlobals;
        private readonly int _parameters;
        private readonly uint[] _localIndex;
        private readonly List<WasmValType> _declared = [];
        private readonly Dictionary<string, uint> _scratch = [];
        private readonly WasmStackEffects _effects;
        private readonly bool _localsMoved;

        public FunctionRewriter(
            WasmSimdScalarizer owner, List<WasmValType> originalLocals, int parameters, List<WasmValType> originalGlobals)
        {
            _owner = owner;
            _originalLocals = originalLocals;
            _originalGlobals = originalGlobals;
            _parameters = parameters;
            _localIndex = new uint[originalLocals.Count];
            var next = 0u;
            for (var local = 0; local < originalLocals.Count; local++)
            {
                _localIndex[local] = next;
                var width = originalLocals[local].IsV128 ? 2u : 1u;
                if (local >= parameters)
                {
                    _declared.Add(originalLocals[local].IsV128 ? WasmValType.I64 : originalLocals[local]);
                    if (width == 2)
                        _declared.Add(WasmValType.I64);
                }
                next += width;
            }
            _localsMoved = originalLocals.Any(local => local.IsV128);
            _effects = new WasmStackEffects(owner._module, owner._originalTypes, originalLocals);
            Changed = _localsMoved;
        }

        public bool Changed { get; private set; }

        public List<WasmValType> DeclaredLocals() => _declared;

        // Whether the body may hold a v128 at all: a function that has no v128 local, uses no
        // SIMD instruction and calls nothing that passes v128 needs no change.
        public bool MayNeedRewrite(WasmFunctionBody body)
        {
            if (_localsMoved)
                return true;
            var reader = new WasmReader(body.Bytes, body.CodeStart);
            while (!reader.AtEnd)
            {
                var instruction = WasmInstruction.Read(reader);
                switch (instruction.Op)
                {
                    case 0x10: case 0x12:
                        if (_owner._originalTypes[(int)_owner._module.FunctionTypes[(int)instruction.Index]]
                            .Mentions(type => type.IsV128))
                            return true;
                        break;
                    case 0x11: case 0x13: case 0x14: case 0x15:
                        if (_owner._originalTypes[(int)instruction.Index].Mentions(type => type.IsV128))
                            return true;
                        break;
                    case 0x02: case 0x03: case 0x04: case 0x06: case 0x1F:
                        if (instruction.Block.Kind == WasmBlockTypeKind.Index
                            ? _owner._originalTypes[(int)instruction.Block.Index].Mentions(type => type.IsV128)
                            : instruction.Block.Value.IsV128)
                            return true;
                        break;
                    case 0x08:
                        if (_owner._originalTypes[(int)_owner._module.TagTypes[(int)instruction.Index]]
                            .Mentions(type => type.IsV128))
                            return true;
                        break;
                    case 0x07:
                        if (_owner._originalTypes[(int)_owner._module.TagTypes[(int)instruction.Index]]
                            .Mentions(type => type.IsV128))
                            return true;
                        break;
                    case 0x1C:
                        if (instruction.Types!.Any(type => type.IsV128))
                            return true;
                        break;
                    case 0x23: case 0x24:
                        if (_originalGlobals[(int)instruction.Index].IsV128)
                            return true;
                        break;
                    default:
                        if (instruction.IsSimd)
                            return true;
                        break;
                }
            }
            return false;
        }

        public List<WasmNode> Rewrite(List<WasmNode> sequence, List<WasmValType> stack, int results)
        {
            var output = new List<WasmNode>();
            foreach (var node in sequence)
            {
                if (node.IsStructured)
                {
                    RewriteStructured(node, stack);
                    output.Add(node);
                    continue;
                }
                if (WasmStackEffects.Ends(node.Op))
                {
                    // What a terminator consumes is already in its lowered form.
                    output.Add(node);
                    return output;
                }
                EmitLeaf(node, stack, output);
            }
            return output;
        }

        private void RewriteStructured(WasmNode node, List<WasmValType> stack)
        {
            var (parameters, results) = _effects.Block(node.Block);
            if (node.Op == 0x04)
                Pop(stack, 1);
            Pop(stack, parameters.Count);
            if (node.Block.Kind == WasmBlockTypeKind.Value && node.Block.Value.IsV128)
            {
                node.Block = new(WasmBlockTypeKind.Index, Index: _owner.PairType());
                Changed = true;
            }
            node.Body = Rewrite(node.Body!, [.. parameters], results.Count);
            if (node.Else is not null)
                node.Else = Rewrite(node.Else, [.. parameters], results.Count);
            foreach (var handler in node.Handlers ?? [])
            {
                var values = handler.Op == 0x07
                    ? _owner._originalTypes[(int)_owner._module.TagTypes[(int)handler.Tag]].Parameters
                    : [];
                handler.Body = Rewrite(handler.Body, [.. values], results.Count);
            }
            stack.AddRange(results);
        }

        private void EmitLeaf(WasmNode node, List<WasmValType> stack, List<WasmNode> output)
        {
            var instruction = node.Instruction;
            if (instruction is null)
            {
                output.Add(node);
                return;
            }
            switch (node.Op)
            {
                case 0x1A:
                    {
                        var top = Pop(stack, 1)[0];
                        output.Add(node);
                        if (top.IsV128)
                        {
                            output.Add(Leaf(new WasmWriter().Byte(0x1A)));
                            Changed = true;
                        }
                        return;
                    }
                case 0x1B:
                case 0x1C:
                    {
                        Pop(stack, 1);
                        var operands = Pop(stack, 2);
                        stack.Add(operands[0]);
                        if (!operands[0].IsV128)
                        {
                            output.Add(node);
                            return;
                        }
                        Changed = true;
                        var condition = Scratch(WasmValType.I32, "condition");
                        var bHigh = Scratch(WasmValType.I64, "s3");
                        var bLow = Scratch(WasmValType.I64, "s2");
                        var aHigh = Scratch(WasmValType.I64, "s1");
                        var aLow = Scratch(WasmValType.I64, "s0");
                        var code = new WasmWriter();
                        Set(code, condition);
                        Set(code, bHigh);
                        Set(code, bLow);
                        Set(code, aHigh);
                        Set(code, aLow);
                        Get(code, aLow);
                        Get(code, bLow);
                        Get(code, condition);
                        code.Byte(0x1B);
                        Get(code, aHigh);
                        Get(code, bHigh);
                        Get(code, condition);
                        code.Byte(0x1B);
                        output.Add(Leaf(code));
                        return;
                    }
                case 0x20:
                case 0x21:
                case 0x22:
                    RewriteLocal(node, instruction, stack, output);
                    return;
                case 0x23:
                case 0x24:
                    if (_owner._highGlobals.TryGetValue(instruction.Index, out var high))
                    {
                        Changed = true;
                        var code = new WasmWriter();
                        if (node.Op == 0x23)
                        {
                            code.Byte(0x23).U32(instruction.Index).Byte(0x23).U32(high);
                            stack.Add(WasmValType.V128);
                        }
                        else
                        {
                            code.Byte(0x24).U32(high).Byte(0x24).U32(instruction.Index);
                            Pop(stack, 1);
                        }
                        output.Add(Leaf(code));
                        return;
                    }
                    break;
            }

            if (instruction.IsSimd)
            {
                Changed = true;
                var signature = WasmSimdOperations.Signature((uint)instruction.SimdOp)!.Value;
                Pop(stack, signature.Inputs.Length);
                output.Add(Leaf(Scalarize(instruction)));
                stack.AddRange(_effects.Of(instruction, stack).Pushes);
                return;
            }

            var (pops, pushes) = _effects.Of(instruction, stack);
            Pop(stack, pops);
            stack.AddRange(pushes);
            output.Add(node);
        }

        private void RewriteLocal(WasmNode node, WasmInstruction instruction, List<WasmValType> stack, List<WasmNode> output)
        {
            var original = (int)instruction.Index;
            var type = _originalLocals[original];
            var low = _localIndex[original];
            if (node.Op != 0x20)
                Pop(stack, 1);
            if (node.Op != 0x21)
                stack.Add(type);
            if (!type.IsV128)
            {
                if (low == instruction.Index)
                    output.Add(node);
                else
                    output.Add(Leaf(new WasmWriter().Byte((byte)node.Op).U32(low)));
                return;
            }
            Changed = true;
            var code = new WasmWriter();
            switch (node.Op)
            {
                case 0x20:
                    Get(code, low);
                    Get(code, low + 1);
                    break;
                case 0x21:
                    Set(code, low + 1);
                    Set(code, low);
                    break;
                default:
                    Set(code, low + 1);
                    code.Byte(0x22).U32(low);
                    Get(code, low + 1);
                    break;
            }
            output.Add(Leaf(code));
        }

        private WasmWriter Scalarize(WasmInstruction instruction)
        {
            var op = instruction.SimdOp;
            var code = new WasmWriter();
            var memory = instruction.Memory;
            var is64 = op is <= 11 or (>= 84 and <= 93) && _owner._module.MemoryIs64[(int)memory.Memory];
            var address = is64 ? WasmValType.I64 : WasmValType.I32;
            switch (op)
            {
                case 0:
                    {
                        var temp = Scratch(address, "address");
                        code.Byte(0x22).U32(temp);
                        Load(code, 0x29, memory, 3, 0, is64);
                        Get(code, temp);
                        Load(code, 0x29, memory, 3, 8, is64);
                        return code;
                    }
                case >= 1 and <= 6:
                    {
                        Load(code, 0x29, memory, 3, 0, is64);
                        code.Byte(0x42).S64(0);
                        int[] extend = [135, 137, 167, 169, 199, 201];
                        return Call(code, _owner.Helper(extend[op - 1], 0, null));
                    }
                case >= 7 and <= 10:
                    {
                        byte[] loads = [0x2D, 0x2F, 0x28, 0x29];
                        Load(code, loads[op - 7], memory, (uint)(op - 7), 0, is64);
                        return Call(code, _owner.Helper(op + 8, 0, null));
                    }
                case 11:
                    {
                        var high = Scratch(WasmValType.I64, "s1");
                        var low = Scratch(WasmValType.I64, "s0");
                        var temp = Scratch(address, "address");
                        Set(code, high);
                        Set(code, low);
                        code.Byte(0x22).U32(temp);
                        Get(code, high);
                        Store(code, 0x37, memory, 3, 8, is64);
                        Get(code, temp);
                        Get(code, low);
                        Store(code, 0x37, memory, 3, 0, is64);
                        return code;
                    }
                case 12:
                    code.Byte(0x42).S64(BitConverter.ToInt64(instruction.Bytes16!, 0));
                    code.Byte(0x42).S64(BitConverter.ToInt64(instruction.Bytes16!, 8));
                    return code;
                case >= 84 and <= 87:
                    {
                        byte[] loads = [0x2D, 0x2F, 0x28, 0x29];
                        int[] replace = [23, 26, 28, 30];
                        var lane = op == 87 ? WasmValType.I64 : WasmValType.I32;
                        var high = Scratch(WasmValType.I64, "s1");
                        var low = Scratch(WasmValType.I64, "s0");
                        var value = Scratch(lane, "lane");
                        Set(code, high);
                        Set(code, low);
                        Load(code, loads[op - 84], memory, (uint)(op - 84), 0, is64);
                        Set(code, value);
                        Get(code, low);
                        Get(code, high);
                        Get(code, value);
                        return Call(code, _owner.Helper(replace[op - 84], instruction.Lane, null));
                    }
                case >= 88 and <= 91:
                    {
                        byte[] stores = [0x3A, 0x3B, 0x36, 0x37];
                        int[] extract = [22, 25, 27, 29];
                        Call(code, _owner.Helper(extract[op - 88], instruction.Lane, null));
                        Store(code, stores[op - 88], memory, (uint)(op - 88), 0, is64);
                        return code;
                    }
                case 92:
                    Load(code, 0x35, memory, 2, 0, is64);
                    code.Byte(0x42).S64(0);
                    return code;
                case 93:
                    Load(code, 0x29, memory, 3, 0, is64);
                    code.Byte(0x42).S64(0);
                    return code;
                default:
                    return Call(code, _owner.Helper(op, instruction.Lane, instruction.Bytes16));
            }
        }

        private static void Load(WasmWriter code, byte op, WasmMemArg memory, uint maxAlign, ulong extra, bool is64) =>
            MemoryAccess(code, op, memory, maxAlign, extra, is64);

        private static void Store(WasmWriter code, byte op, WasmMemArg memory, uint maxAlign, ulong extra, bool is64) =>
            MemoryAccess(code, op, memory, maxAlign, extra, is64);

        private static void MemoryAccess(WasmWriter code, byte op, WasmMemArg memory, uint maxAlign, ulong extra, bool is64)
        {
            var offset = memory.Offset + extra;
            if (offset < memory.Offset || (!is64 && offset > uint.MaxValue))
                throw Unsupported("has a v128 access whose offset overflows when split");
            code.Byte(op);
            new WasmMemArg(Math.Min(memory.Align, maxAlign), memory.Memory, offset).Write(code);
        }

        private static WasmWriter Call(WasmWriter code, uint function)
        {
            code.Byte(0x10).U32(function);
            return code;
        }

        private uint Scratch(WasmValType type, string name)
        {
            var key = $"{name}:{type.Code}";
            if (_scratch.TryGetValue(key, out var existing))
                return existing;
            var index = ExpandedParameters() + (uint)_declared.Count;
            _declared.Add(type);
            _scratch[key] = index;
            return index;
        }

        private uint ExpandedParameters()
        {
            var count = 0u;
            for (var parameter = 0; parameter < _parameters; parameter++)
                count += _originalLocals[parameter].IsV128 ? 2u : 1u;
            return count;
        }

        private static void Get(WasmWriter code, uint local) => code.Byte(0x20).U32(local);

        private static void Set(WasmWriter code, uint local) => code.Byte(0x21).U32(local);

        private static WasmNode Leaf(WasmWriter code) => WasmNode.Leaf(code.ToArray(), 0x01);

        private static List<WasmValType> Pop(List<WasmValType> stack, int count)
        {
            if (count > stack.Count)
                throw WasmReader.Invalid("pops more values than its block holds");
            var popped = stack.GetRange(stack.Count - count, count);
            stack.RemoveRange(stack.Count - count, count);
            return popped;
        }
    }
}
