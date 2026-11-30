// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace NetWasm.Compiler.ComponentModel.WasiPreview1;

/// <summary>An export the lowered module keeps, renamed from <paramref name="From"/> to <paramref name="To"/>.</summary>
internal sealed record WasiPreview1Export(byte Kind, string From, string To)
{
    public const byte Function = 0;
    public const byte Memory = 2;
}

/// <summary>
/// Rewrites a merged core module into the instruction set the WAMR interpreter runs: fixed-width
/// SIMD becomes scalar code over pairs of i64 halves, try_table blocks become legacy try blocks,
/// custom sections are dropped and only the selected exports are kept.
/// </summary>
internal static class WasiPreview1ModuleLowerer
{
    private const int MaximumLocals = 1_000_000;

    public static byte[] Lower(byte[] module, IReadOnlyList<WasiPreview1Export> exports)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(exports);
        return new Lowering(module, exports).Run();
    }

    private enum Section : byte
    {
        Custom = 0,
        Type = 1,
        Import = 2,
        Function = 3,
        Global = 6,
        Export = 7,
        Code = 10,
        Tag = 13,
    }

    private enum Kind : byte
    {
        Scalar,
        Vector,
        Unknown,
    }

    private enum FrameKind : byte
    {
        Function,
        Block,
        Loop,
        If,
        Try,
        TryTable,
    }

    private sealed record Catch(byte Kind, uint Tag, uint Label);

    private sealed class Frame(FrameKind kind, int height, Kind[] parameters, Kind[] results)
    {
        public FrameKind Kind { get; } = kind;

        public int Height { get; } = height;

        public Kind[] Parameters { get; } = parameters;

        public Kind[] Results { get; } = results;

        public bool Unreachable { get; set; }

        public List<Catch> Catches { get; } = [];
    }

    private sealed class Lowering(byte[] module, IReadOnlyList<WasiPreview1Export> exports)
    {
        private static readonly byte[] Header = [0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00];

        private readonly List<(byte Id, int Start, int End)> _sections = [];
        private readonly List<WasiPreview1FunctionType> _types = [];
        private readonly List<WasiPreview1FunctionType> _addedTypes = [];
        private readonly Dictionary<string, uint> _addedTypeIndexes = new(StringComparer.Ordinal);
        private readonly List<uint> _functionTypes = [];
        private readonly List<uint> _tagTypes = [];
        private readonly List<uint> _helperTypes = [];
        private readonly List<byte[]> _helperBodies = [];
        private readonly Dictionary<string, uint> _helpers = new(StringComparer.Ordinal);
        private int _definedFunctions;
        private byte[]? _code;

        public byte[] Run()
        {
            if (module.Length < Header.Length || !module.AsSpan(0, Header.Length).SequenceEqual(Header))
            {
                throw WasiPreview1Reader.Invalid("input is not a WebAssembly core module");
            }
            var reader = new WasiPreview1Reader(module, Header.Length, module.Length);
            while (!reader.AtEnd)
            {
                var id = reader.Byte();
                var size = checked((int)reader.U32());
                var start = reader.Position;
                reader.Span(size);
                _sections.Add((id, start, reader.Position));
            }

            foreach (var (id, start, end) in _sections)
            {
                var section = new WasiPreview1Reader(module, start, end);
                switch ((Section)id)
                {
                    case Section.Type:
                        ReadTypes(section);
                        break;
                    case Section.Import:
                        ReadImports(section);
                        break;
                    case Section.Function:
                        ReadFunctions(section);
                        break;
                    case Section.Global:
                        ReadGlobals(section);
                        break;
                    case Section.Tag:
                        ReadTags(section);
                        break;
                }
            }

            foreach (var (id, start, end) in _sections)
            {
                if ((Section)id == Section.Code)
                {
                    _code = LowerCode(new WasiPreview1Reader(module, start, end));
                }
            }

            var output = new WasiPreview1Writer().Bytes(Header);
            var wroteExports = false;
            foreach (var (id, start, end) in _sections)
            {
                var payload = module.AsSpan(start, end - start);
                switch ((Section)id)
                {
                    case Section.Custom:
                        break;
                    case Section.Type:
                        output.Section(id, WriteTypes());
                        break;
                    case Section.Function:
                        output.Section(id, WriteFunctions(new WasiPreview1Reader(module, start, end)));
                        break;
                    case Section.Export:
                        output.Section(id, WriteExports(new WasiPreview1Reader(module, start, end)));
                        wroteExports = true;
                        break;
                    case Section.Code:
                        output.Section(id, new WasiPreview1Writer().Bytes(_code));
                        break;
                    default:
                        output.Section(id, new WasiPreview1Writer().Bytes(payload));
                        break;
                }
            }
            return wroteExports ? output.ToArray() : throw WasiPreview1Reader.Invalid("module has no exports");
        }

        private void ReadTypes(WasiPreview1Reader reader)
        {
            var count = reader.U32();
            for (var index = 0u; index < count; index++)
            {
                _types.Add(WasiPreview1FunctionType.Read(reader));
            }
        }

        private void ReadImports(WasiPreview1Reader reader)
        {
            var count = reader.U32();
            for (var index = 0u; index < count; index++)
            {
                reader.Name();
                reader.Name();
                var kind = reader.Byte();
                switch (kind)
                {
                    case 0:
                        _functionTypes.Add(FunctionTypeIndex(reader.U32()));
                        break;
                    case 1:
                        reader.Byte();
                        SkipLimits(reader);
                        break;
                    case 2:
                        SkipLimits(reader);
                        break;
                    case 3:
                        RequireScalarGlobal(reader);
                        break;
                    case 4:
                        reader.Byte();
                        _tagTypes.Add(FunctionTypeIndex(reader.U32()));
                        break;
                    default:
                        throw WasiPreview1Reader.Invalid($"module has an import of unknown kind {kind}");
                }
            }
        }

        private void ReadFunctions(WasiPreview1Reader reader)
        {
            var count = reader.U32();
            for (var index = 0u; index < count; index++)
            {
                _functionTypes.Add(FunctionTypeIndex(reader.U32()));
            }
            _definedFunctions = checked((int)count);
        }

        private static void ReadGlobals(WasiPreview1Reader reader)
        {
            var count = reader.U32();
            for (var index = 0u; index < count; index++)
            {
                RequireScalarGlobal(reader);
                SkipConstantExpression(reader);
            }
        }

        private void ReadTags(WasiPreview1Reader reader)
        {
            var count = reader.U32();
            for (var index = 0u; index < count; index++)
            {
                reader.Byte();
                _tagTypes.Add(FunctionTypeIndex(reader.U32()));
            }
        }

        private uint FunctionTypeIndex(uint index) =>
            index < _types.Count ? index : throw WasiPreview1Reader.Invalid("module refers to a type it does not define");

        private static void SkipLimits(WasiPreview1Reader reader)
        {
            var flags = reader.Byte();
            reader.U64();
            if ((flags & 1) != 0)
            {
                reader.U64();
            }
        }

        private static void RequireScalarGlobal(WasiPreview1Reader reader)
        {
            if (WasiPreview1FunctionType.ValueType(reader) == WasiPreview1ValueTypes.V128)
            {
                throw WasiPreview1Reader.Invalid("module has a v128 global, which WASI Preview 1 output cannot lower");
            }
            reader.Byte();
        }

        private static void SkipConstantExpression(WasiPreview1Reader reader)
        {
            while (true)
            {
                var op = reader.Byte();
                switch (op)
                {
                    case 0x0B:
                        return;
                    case 0x41 or 0x42:
                        reader.S64();
                        break;
                    case 0x43:
                        reader.Span(4);
                        break;
                    case 0x44:
                        reader.Span(8);
                        break;
                    case 0x23 or 0xD2:
                        reader.U32();
                        break;
                    case 0xD0:
                        reader.S64();
                        break;
                    case 0x6A or 0x6B or 0x6C or 0x7C or 0x7D or 0x7E:
                        break;
                    default:
                        throw WasiPreview1Reader.Invalid($"module has a constant expression with instruction 0x{op:x2}");
                }
            }
        }

        private WasiPreview1Writer WriteTypes()
        {
            var payload = new WasiPreview1Writer().U32((uint)(_types.Count + _addedTypes.Count));
            foreach (var type in _types.Concat(_addedTypes))
            {
                Lowered(type).Write(payload);
            }
            return payload;
        }

        private WasiPreview1Writer WriteFunctions(WasiPreview1Reader reader)
        {
            var count = reader.U32();
            var payload = new WasiPreview1Writer().U32(checked(count + (uint)_helperTypes.Count));
            payload.Bytes(reader.Span(reader.End - reader.Position));
            foreach (var type in _helperTypes)
            {
                payload.U32(type);
            }
            return payload;
        }

        private WasiPreview1Writer WriteExports(WasiPreview1Reader reader)
        {
            var found = new Dictionary<WasiPreview1Export, uint>();
            var count = reader.U32();
            for (var index = 0u; index < count; index++)
            {
                var name = reader.Name();
                var kind = reader.Byte();
                var item = reader.U32();
                foreach (var export in exports)
                {
                    if (export.From == name && export.Kind == kind)
                    {
                        found[export] = item;
                    }
                }
            }
            var payload = new WasiPreview1Writer().U32((uint)exports.Count);
            foreach (var export in exports)
            {
                if (!found.TryGetValue(export, out var item))
                {
                    throw WasiPreview1Reader.Invalid($"module does not export '{export.From}'");
                }
                payload.Name(export.To).Byte(export.Kind).U32(item);
            }
            return payload;
        }

        private static WasiPreview1FunctionType Lowered(WasiPreview1FunctionType type) =>
            new(Expand(type.Parameters), Expand(type.Results));

        private static byte[] Expand(byte[] types)
        {
            if (!types.Contains(WasiPreview1ValueTypes.V128))
            {
                return types;
            }
            var expanded = new List<byte>();
            foreach (var type in types)
            {
                if (type == WasiPreview1ValueTypes.V128)
                {
                    expanded.Add(WasiPreview1ValueTypes.I64);
                    expanded.Add(WasiPreview1ValueTypes.I64);
                }
                else
                {
                    expanded.Add(type);
                }
            }
            return [.. expanded];
        }

        private static Kind[] Kinds(byte[] types) =>
            [.. types.Select(type => type == WasiPreview1ValueTypes.V128 ? Kind.Vector : Kind.Scalar)];

        // A new type, already in lowered form, appended after the module's own types.
        private uint AddedType(WasiPreview1FunctionType type)
        {
            if (!_addedTypeIndexes.TryGetValue(type.Key, out var index))
            {
                index = (uint)(_types.Count + _addedTypes.Count);
                _addedTypes.Add(type);
                _addedTypeIndexes.Add(type.Key, index);
            }
            return index;
        }

        private uint Helper(string key, WasiPreview1FunctionType type, Func<byte[]> body)
        {
            if (!_helpers.TryGetValue(key, out var index))
            {
                index = (uint)(_functionTypes.Count + _helperBodies.Count);
                _helperTypes.Add(AddedType(type));
                _helperBodies.Add(body());
                _helpers.Add(key, index);
            }
            return index;
        }

        private byte[] LowerCode(WasiPreview1Reader reader)
        {
            var count = reader.U32();
            if (count != _definedFunctions)
            {
                throw WasiPreview1Reader.Invalid("module has a code section that does not match its function section");
            }
            var bodies = new List<byte[]>();
            var firstDefined = _functionTypes.Count - _definedFunctions;
            for (var index = 0; index < count; index++)
            {
                var size = checked((int)reader.U32());
                var start = reader.Position;
                reader.Span(size);
                var type = _types[(int)_functionTypes[firstDefined + index]];
                bodies.Add(new BodyLowering(this, new WasiPreview1Reader(module, start, start + size), type).Run());
            }
            var payload = new WasiPreview1Writer().U32(checked(count + (uint)_helperBodies.Count));
            foreach (var body in bodies.Concat(_helperBodies))
            {
                payload.U32((uint)body.Length).Bytes(body);
            }
            return payload.ToArray();
        }

        private sealed class BodyLowering(Lowering owner, WasiPreview1Reader reader, WasiPreview1FunctionType type)
        {
            private readonly WasiPreview1Writer _output = new();
            private readonly List<Kind> _stack = [];
            private readonly List<Frame> _frames = [];
            private readonly List<(uint Index, bool Vector)> _locals = [];

            public byte[] Run()
            {
                ReadLocals();
                _frames.Add(new Frame(FrameKind.Function, 0, [], Kinds(type.Results)));
                while (_frames.Count > 0)
                {
                    Instruction();
                }
                if (!reader.AtEnd)
                {
                    throw WasiPreview1Reader.Invalid("module has a function body with code after its end");
                }
                return _output.ToArray();
            }

            private void ReadLocals()
            {
                var next = 0u;
                foreach (var parameter in type.Parameters)
                {
                    next = AddLocal(next, parameter);
                }
                var groups = new List<(uint Count, byte Type)>();
                var declared = reader.U32();
                var total = 0L;
                for (var index = 0u; index < declared; index++)
                {
                    var count = reader.U32();
                    var local = WasiPreview1FunctionType.ValueType(reader);
                    total += count;
                    if (total > MaximumLocals)
                    {
                        throw WasiPreview1Reader.Invalid("module has a function with too many locals");
                    }
                    for (var item = 0u; item < count; item++)
                    {
                        next = AddLocal(next, local);
                    }
                    var lowered = local == WasiPreview1ValueTypes.V128 ? WasiPreview1ValueTypes.I64 : local;
                    var slots = local == WasiPreview1ValueTypes.V128 ? count * 2 : count;
                    if (groups.Count > 0 && groups[^1].Type == lowered)
                    {
                        groups[^1] = (groups[^1].Count + slots, lowered);
                    }
                    else if (slots > 0)
                    {
                        groups.Add((slots, lowered));
                    }
                }
                _output.U32((uint)groups.Count);
                foreach (var (count, local) in groups)
                {
                    _output.U32(count).Byte(local);
                }
            }

            private uint AddLocal(uint next, byte local)
            {
                var vector = local == WasiPreview1ValueTypes.V128;
                _locals.Add((next, vector));
                return next + (vector ? 2u : 1u);
            }

            private Frame Top => _frames[^1];

            private void Push(Kind kind) => _stack.Add(kind);

            private void Push(IEnumerable<Kind> kinds) => _stack.AddRange(kinds);

            private void PushScalar() => _stack.Add(Kind.Scalar);

            private Kind Pop()
            {
                var frame = Top;
                if (_stack.Count > frame.Height)
                {
                    var kind = _stack[^1];
                    _stack.RemoveAt(_stack.Count - 1);
                    return kind;
                }
                return frame.Unreachable
                    ? Kind.Unknown
                    : throw WasiPreview1Reader.Invalid("module has a function whose operand stack underflows");
            }

            private void Pop(int count)
            {
                for (var index = 0; index < count; index++)
                {
                    Pop();
                }
            }

            private void Pop(Kind[] kinds) => Pop(kinds.Length);

            private void MarkUnreachable()
            {
                var frame = Top;
                _stack.RemoveRange(frame.Height, _stack.Count - frame.Height);
                frame.Unreachable = true;
            }

            private void Reset(Frame frame, IEnumerable<Kind> kinds)
            {
                _stack.RemoveRange(frame.Height, _stack.Count - frame.Height);
                _stack.AddRange(kinds);
                frame.Unreachable = false;
            }

            private WasiPreview1FunctionType FunctionType(uint function) =>
                function < owner._functionTypes.Count
                    ? owner._types[(int)owner._functionTypes[(int)function]]
                    : throw WasiPreview1Reader.Invalid("module calls a function it does not define");

            private WasiPreview1FunctionType Type(uint index) =>
                index < owner._types.Count
                    ? owner._types[(int)index]
                    : throw WasiPreview1Reader.Invalid("module refers to a type it does not define");

            private WasiPreview1FunctionType TagType(uint tag) =>
                tag < owner._tagTypes.Count
                    ? owner._types[(int)owner._tagTypes[(int)tag]]
                    : throw WasiPreview1Reader.Invalid("module refers to a tag it does not define");

            private (Kind[] Parameters, Kind[] Results) BlockType()
            {
                var first = reader.Bytes[reader.Position];
                if (first == 0x40)
                {
                    _output.Byte(reader.Byte());
                    return ([], []);
                }
                if (first == WasiPreview1ValueTypes.V128)
                {
                    reader.Byte();
                    _output.S64(owner.AddedType(new([], [WasiPreview1ValueTypes.I64, WasiPreview1ValueTypes.I64])));
                    return ([], [Kind.Vector]);
                }
                if (WasiPreview1ValueTypes.IsSupported(first))
                {
                    _output.Byte(reader.Byte());
                    return ([], [Kind.Scalar]);
                }
                var index = reader.S64();
                if (index < 0 || index >= owner._types.Count)
                {
                    throw WasiPreview1Reader.Invalid("module has a block with an invalid type");
                }
                _output.S64(index);
                var block = owner._types[(int)index];
                return (Kinds(block.Parameters), Kinds(block.Results));
            }

            private void Enter(FrameKind kind, (Kind[] Parameters, Kind[] Results) block)
            {
                Pop(block.Parameters);
                _frames.Add(new Frame(kind, _stack.Count, block.Parameters, block.Results));
                Push(block.Parameters);
            }

            private void Copy(int start) => _output.Bytes(reader.Bytes.AsSpan(start, reader.Position - start));

            private void Instruction()
            {
                var start = reader.Position;
                var op = reader.Byte();
                switch (op)
                {
                    case 0x00:
                        Copy(start);
                        MarkUnreachable();
                        return;
                    case 0x01:
                        Copy(start);
                        return;
                    case 0x02 or 0x03 or 0x06:
                        _output.Byte(op);
                        Enter(op switch { 0x02 => FrameKind.Block, 0x03 => FrameKind.Loop, _ => FrameKind.Try }, BlockType());
                        return;
                    case 0x04:
                        _output.Byte(op);
                        var conditional = BlockType();
                        Pop();
                        Enter(FrameKind.If, conditional);
                        return;
                    case 0x05:
                        Copy(start);
                        Reset(Top, Top.Parameters);
                        return;
                    case 0x07:
                        var tag = TagType(reader.U32());
                        Copy(start);
                        Reset(Top, Kinds(tag.Parameters));
                        return;
                    case 0x19:
                        Copy(start);
                        Reset(Top, []);
                        return;
                    case 0x0B:
                        End();
                        return;
                    case 0x18:
                        reader.U32();
                        Copy(start);
                        Close();
                        return;
                    case 0x08:
                        Pop(Kinds(TagType(reader.U32()).Parameters));
                        Copy(start);
                        MarkUnreachable();
                        return;
                    case 0x09 or 0x0C:
                        reader.U32();
                        Copy(start);
                        MarkUnreachable();
                        return;
                    case 0x0D:
                        reader.U32();
                        Copy(start);
                        Pop();
                        return;
                    case 0x0E:
                        var targets = reader.U32();
                        for (var index = 0u; index <= targets; index++)
                        {
                            reader.U32();
                        }
                        Copy(start);
                        MarkUnreachable();
                        return;
                    case 0x0F:
                        Copy(start);
                        MarkUnreachable();
                        return;
                    case 0x10:
                        var callee = FunctionType(reader.U32());
                        Copy(start);
                        Pop(Kinds(callee.Parameters));
                        Push(Kinds(callee.Results));
                        return;
                    case 0x11:
                        var indirect = Type(reader.U32());
                        reader.U32();
                        Copy(start);
                        Pop();
                        Pop(Kinds(indirect.Parameters));
                        Push(Kinds(indirect.Results));
                        return;
                    case 0x12:
                        FunctionType(reader.U32());
                        Copy(start);
                        MarkUnreachable();
                        return;
                    case 0x13:
                        Type(reader.U32());
                        reader.U32();
                        Copy(start);
                        MarkUnreachable();
                        return;
                    case 0x1A:
                        Copy(start);
                        if (Pop() == Kind.Vector)
                        {
                            _output.Byte(0x1A);
                        }
                        return;
                    case 0x1B:
                        Select(start, false);
                        return;
                    case 0x1C:
                        var count = reader.U32();
                        if (count != 1)
                        {
                            throw WasiPreview1Reader.Invalid("module has a typed select with more than one type");
                        }
                        var selected = WasiPreview1FunctionType.ValueType(reader);
                        Select(start, selected == WasiPreview1ValueTypes.V128);
                        return;
                    case 0x1F:
                        TryTable();
                        return;
                    case 0x20 or 0x21 or 0x22:
                        Local(op);
                        return;
                    case 0x23:
                        reader.U32();
                        Copy(start);
                        PushScalar();
                        return;
                    case 0x24:
                        reader.U32();
                        Copy(start);
                        Pop();
                        return;
                    case 0x25:
                        reader.U32();
                        Copy(start);
                        Pop();
                        PushScalar();
                        return;
                    case 0x26:
                        reader.U32();
                        Copy(start);
                        Pop(2);
                        return;
                    case >= 0x28 and <= 0x35:
                        MemoryArgument();
                        Copy(start);
                        Pop();
                        PushScalar();
                        return;
                    case >= 0x36 and <= 0x3E:
                        MemoryArgument();
                        Copy(start);
                        Pop(2);
                        return;
                    case 0x3F:
                        reader.U32();
                        Copy(start);
                        PushScalar();
                        return;
                    case 0x40:
                        reader.U32();
                        Copy(start);
                        Pop();
                        PushScalar();
                        return;
                    case 0x41 or 0x42:
                        reader.S64();
                        Copy(start);
                        PushScalar();
                        return;
                    case 0x43:
                        reader.Span(4);
                        Copy(start);
                        PushScalar();
                        return;
                    case 0x44:
                        reader.Span(8);
                        Copy(start);
                        PushScalar();
                        return;
                    case 0x45 or 0x50 or (>= 0x67 and <= 0x69) or (>= 0x79 and <= 0x7B)
                        or (>= 0x8B and <= 0x91) or (>= 0x99 and <= 0x9F) or (>= 0xA7 and <= 0xC4):
                        Copy(start);
                        Pop();
                        PushScalar();
                        return;
                    case (>= 0x46 and <= 0x4F) or (>= 0x51 and <= 0x66) or (>= 0x6A and <= 0x78)
                        or (>= 0x7C and <= 0x8A) or (>= 0x92 and <= 0x98) or (>= 0xA0 and <= 0xA6):
                        Copy(start);
                        Pop(2);
                        PushScalar();
                        return;
                    case 0xD0:
                        reader.S64();
                        Copy(start);
                        PushScalar();
                        return;
                    case 0xD1:
                        Copy(start);
                        Pop();
                        PushScalar();
                        return;
                    case 0xD2:
                        reader.U32();
                        Copy(start);
                        PushScalar();
                        return;
                    case 0xFC:
                        Miscellaneous(start);
                        return;
                    case 0xFD:
                        Simd();
                        return;
                    default:
                        throw WasiPreview1Reader.Invalid(
                            $"module uses instruction 0x{op:x2}, which WASI Preview 1 output cannot lower");
                }
            }

            private void End()
            {
                var frame = Top;
                if (frame.Kind == FrameKind.TryTable)
                {
                    var tags = new HashSet<uint>();
                    foreach (var handler in frame.Catches)
                    {
                        if (handler.Kind == 0)
                        {
                            if (!tags.Add(handler.Tag))
                            {
                                continue;
                            }
                            _output.Byte(0x07).U32(handler.Tag);
                        }
                        else
                        {
                            _output.Byte(0x19);
                        }
                        // The handler's label counts from outside the try_table; inside the
                        // legacy catch the try block itself is one more label deep.
                        _output.Byte(0x0C).U32(checked(handler.Label + 1));
                        if (handler.Kind == 2)
                        {
                            break;
                        }
                    }
                }
                _output.Byte(0x0B);
                Close();
            }

            private void Close()
            {
                var frame = Top;
                _frames.RemoveAt(_frames.Count - 1);
                _stack.RemoveRange(frame.Height, _stack.Count - frame.Height);
                _stack.AddRange(frame.Results);
            }

            private void TryTable()
            {
                _output.Byte(0x06);
                var block = BlockType();
                var catches = new List<Catch>();
                var count = reader.U32();
                for (var index = 0u; index < count; index++)
                {
                    var kind = reader.Byte();
                    switch (kind)
                    {
                        case 0:
                            var tag = reader.U32();
                            TagType(tag);
                            catches.Add(new(kind, tag, reader.U32()));
                            break;
                        case 2:
                            catches.Add(new(kind, 0, reader.U32()));
                            break;
                        default:
                            throw WasiPreview1Reader.Invalid(
                                "module catches an exception reference, which WASI Preview 1 output cannot lower");
                    }
                }
                Enter(FrameKind.TryTable, block);
                Top.Catches.AddRange(catches);
            }

            private void Select(int start, bool typedVector)
            {
                Pop();
                var second = Pop();
                var first = Pop();
                if (typedVector || first == Kind.Vector || second == Kind.Vector)
                {
                    _output.Byte(0x10).U32(owner.Helper(
                        "select", WasiPreview1SimdHelpers.SelectSignature(), WasiPreview1SimdHelpers.SelectBody));
                    Push(Kind.Vector);
                    return;
                }
                Copy(start);
                Push(first == Kind.Unknown ? second : first);
            }

            private void Local(byte op)
            {
                var index = reader.U32();
                if (index >= _locals.Count)
                {
                    throw WasiPreview1Reader.Invalid("module refers to a local it does not declare");
                }
                var (slot, vector) = _locals[(int)index];
                if (!vector)
                {
                    _output.Byte(op).U32(slot);
                    if (op == 0x20)
                    {
                        PushScalar();
                    }
                    else if (op == 0x21)
                    {
                        Pop();
                    }
                    else
                    {
                        Pop();
                        PushScalar();
                    }
                    return;
                }
                switch (op)
                {
                    case 0x20:
                        _output.Byte(0x20).U32(slot).Byte(0x20).U32(slot + 1);
                        Push(Kind.Vector);
                        break;
                    case 0x21:
                        _output.Byte(0x21).U32(slot + 1).Byte(0x21).U32(slot);
                        Pop();
                        break;
                    default:
                        _output.Byte(0x21).U32(slot + 1).Byte(0x22).U32(slot).Byte(0x20).U32(slot + 1);
                        Pop();
                        Push(Kind.Vector);
                        break;
                }
            }

            private (uint Memory, ulong Offset) MemoryArgument()
            {
                var align = reader.U32();
                var memory = (align & 0x40) != 0 ? reader.U32() : 0u;
                return (memory, reader.U64());
            }

            private void Miscellaneous(int start)
            {
                var op = reader.U32();
                switch (op)
                {
                    case <= 7:
                        Copy(start);
                        Pop();
                        PushScalar();
                        return;
                    case 8 or 10 or 12 or 14:
                        reader.U32();
                        reader.U32();
                        Copy(start);
                        Pop(3);
                        return;
                    case 9 or 13:
                        reader.U32();
                        Copy(start);
                        return;
                    case 11 or 17:
                        reader.U32();
                        Copy(start);
                        Pop(3);
                        return;
                    case 15:
                        reader.U32();
                        Copy(start);
                        Pop(2);
                        PushScalar();
                        return;
                    case 16:
                        reader.U32();
                        Copy(start);
                        PushScalar();
                        return;
                    default:
                        throw WasiPreview1Reader.Invalid(
                            $"module uses instruction 0xfc {op}, which WASI Preview 1 output cannot lower");
                }
            }

            private void Simd()
            {
                var op = reader.U32();
                var shape = WasiPreview1SimdHelpers.Shape(op);
                var offset = 0u;
                byte lane = 0;
                byte[] bytes = [];
                if (shape.Immediate is WasiPreview1SimdImmediate.MemoryArgument or WasiPreview1SimdImmediate.MemoryArgumentAndLane)
                {
                    var (memory, memoryOffset) = MemoryArgument();
                    if (memory != 0 || memoryOffset > uint.MaxValue - 8)
                    {
                        throw WasiPreview1Reader.Invalid("module has a SIMD memory access outside the first 32-bit memory");
                    }
                    offset = (uint)memoryOffset;
                }
                if (shape.Immediate is WasiPreview1SimdImmediate.Lane or WasiPreview1SimdImmediate.MemoryArgumentAndLane)
                {
                    lane = reader.Byte();
                }
                if (shape.Immediate == WasiPreview1SimdImmediate.Bytes16)
                {
                    bytes = reader.Span(16).ToArray();
                }

                foreach (var input in shape.Inputs)
                {
                    _ = input;
                    Pop();
                }
                if (op == 12)
                {
                    _output.Byte(0x42).S64(BitConverter.ToInt64(bytes, 0));
                    _output.Byte(0x42).S64(BitConverter.ToInt64(bytes, 8));
                }
                else
                {
                    var key = $"simd:{op}:{offset}:{lane}:{Convert.ToHexString(bytes)}";
                    var function = owner.Helper(
                        key,
                        WasiPreview1SimdHelpers.Signature(shape.Inputs, shape.Output),
                        () => WasiPreview1SimdHelpers.Body(op, shape, offset, lane, bytes));
                    _output.Byte(0x10).U32(function);
                }
                switch (shape.Output)
                {
                    case 'v':
                        Push(Kind.Vector);
                        break;
                    case '-':
                        break;
                    default:
                        PushScalar();
                        break;
                }
            }
        }
    }
}
