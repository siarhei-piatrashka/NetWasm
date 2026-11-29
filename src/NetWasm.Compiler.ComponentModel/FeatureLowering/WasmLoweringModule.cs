// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

internal sealed class WasmFunctionType(List<WasmValType> parameters, List<WasmValType> results)
{
    public List<WasmValType> Parameters { get; } = parameters;
    public List<WasmValType> Results { get; } = results;

    public bool Mentions(Func<WasmValType, bool> predicate) =>
        Parameters.Any(predicate) || Results.Any(predicate);
}

internal sealed record WasmLoweringImport(string Module, string Name, byte Kind, byte[] Descriptor);

internal sealed record WasmLoweringExport(string Name, byte Kind, uint Index);

internal sealed class WasmGlobalDefinition(WasmValType type, bool mutable, byte[] initializer)
{
    public WasmValType Type { get; set; } = type;
    public bool Mutable { get; } = mutable;
    // The initializer expression, including its end.
    public byte[] Initializer { get; set; } = initializer;
}

internal sealed class WasmFunctionBody(List<WasmValType> locals, byte[] bytes, int codeStart)
{
    // The declared locals, one entry per local.
    public List<WasmValType> Locals { get; set; } = locals;
    public byte[] Bytes { get; set; } = bytes;
    // Where the instructions start in Bytes.
    public int CodeStart { get; set; } = codeStart;
    public bool Changed { get; set; }
}

/// <summary>
/// A core module read for feature lowering: what a lowering can rewrite is parsed, and every
/// other section is kept as it was.
/// </summary>
internal sealed class WasmLoweringModule
{
    public const byte TypeSection = 1;
    public const byte ImportSection = 2;
    public const byte FunctionSection = 3;
    public const byte TableSection = 4;
    public const byte MemorySection = 5;
    public const byte GlobalSection = 6;
    public const byte ExportSection = 7;
    public const byte CodeSection = 10;
    public const byte TagSection = 13;
    private static readonly byte[] SectionOrder = [1, 2, 3, 4, 5, 13, 6, 7, 8, 9, 12, 10, 11];

    public List<(byte Id, string? Name, byte[] Payload)> Sections { get; } = [];
    public List<WasmFunctionType> Types { get; } = [];
    public List<WasmLoweringImport> Imports { get; } = [];
    public int ImportedFunctions { get; private set; }
    public int ImportedGlobals { get; private set; }
    // Each function's type index, imports first.
    public List<uint> FunctionTypes { get; } = [];
    public List<WasmValType> TableTypes { get; } = [];
    public List<bool> TableIs64 { get; } = [];
    public List<bool> MemoryIs64 { get; } = [];
    public List<WasmValType> GlobalTypes { get; } = [];
    public List<WasmGlobalDefinition> Globals { get; } = [];
    public List<uint> TagTypes { get; } = [];
    public List<WasmLoweringExport> Exports { get; } = [];
    public List<WasmFunctionBody> Bodies { get; } = [];

    public static WasmLoweringModule Read(byte[] bytes)
    {
        if (bytes.Length < 8 || bytes[0] != 0 || bytes[1] != (byte)'a' || bytes[2] != (byte)'s' ||
            bytes[3] != (byte)'m' || bytes[4] != 1 || bytes[5] != 0 || bytes[6] != 0 || bytes[7] != 0)
            throw WasmReader.Invalid("is not a core WebAssembly module");
        var module = new WasmLoweringModule();
        var reader = new WasmReader(bytes, 8);
        while (!reader.AtEnd)
        {
            var id = reader.Byte();
            var size = checked((int)reader.U32());
            var start = reader.Position;
            var payload = reader.Take(size);
            string? name = null;
            if (id == 0)
                name = new WasmReader(bytes, start, start + size).Name();
            module.Sections.Add((id, name, payload));
            module.Parse(id, payload);
        }
        return module;
    }

    public WasmFunctionType FunctionType(uint function) => Types[(int)FunctionTypes[(int)function]];

    public (List<WasmValType> Parameters, List<WasmValType> Results) BlockSignature(WasmBlockType type) =>
        type.Kind switch
        {
            WasmBlockTypeKind.Empty => ([], []),
            WasmBlockTypeKind.Value => ([], [type.Value]),
            _ => (Types[(int)type.Index].Parameters, Types[(int)type.Index].Results),
        };

    public uint AddType(WasmFunctionType type)
    {
        for (var index = 0; index < Types.Count; index++)
        {
            if (Types[index].Parameters.SequenceEqual(type.Parameters) &&
                Types[index].Results.SequenceEqual(type.Results))
                return (uint)index;
        }
        Types.Add(type);
        return (uint)(Types.Count - 1);
    }

    public byte[] Write(bool typesChanged, bool globalsChanged, bool functionsChanged)
    {
        var replaced = new Dictionary<byte, byte[]>();
        if (typesChanged)
            replaced[TypeSection] = WriteTypes();
        if (globalsChanged)
            replaced[GlobalSection] = WriteGlobals();
        if (functionsChanged)
        {
            replaced[FunctionSection] = WriteFunctions();
            replaced[CodeSection] = WriteCode();
        }

        var output = new WasmWriter().Bytes([0, (byte)'a', (byte)'s', (byte)'m', 1, 0, 0, 0]);
        var written = new HashSet<byte>();
        void Emit(byte id, byte[] payload) => output.Byte(id).U32((uint)payload.Length).Bytes(payload);
        void EmitMissingBefore(byte id)
        {
            var rank = Array.IndexOf(SectionOrder, id);
            foreach (var pending in replaced.Keys.OrderBy(key => Array.IndexOf(SectionOrder, key)).ToList())
            {
                if (!written.Contains(pending) && Array.IndexOf(SectionOrder, pending) < rank)
                {
                    Emit(pending, replaced[pending]);
                    written.Add(pending);
                }
            }
        }

        foreach (var (id, _, payload) in Sections)
        {
            if (id != 0)
                EmitMissingBefore(id);
            if (replaced.TryGetValue(id, out var replacement))
            {
                Emit(id, replacement);
                written.Add(id);
            }
            else
                Emit(id, payload);
        }
        EmitMissingBefore(byte.MaxValue);
        foreach (var pending in replaced.Keys.OrderBy(key => Array.IndexOf(SectionOrder, key)))
        {
            if (!written.Contains(pending))
                Emit(pending, replaced[pending]);
        }
        return output.ToArray();
    }

    public void ReplaceCustomSection(string name, byte[]? contents)
    {
        for (var index = 0; index < Sections.Count; index++)
        {
            if (Sections[index].Id != 0 || Sections[index].Name != name)
                continue;
            if (contents is null)
                Sections.RemoveAt(index);
            else
                Sections[index] = (0, name, new WasmWriter().Name(name).Bytes(contents).ToArray());
            return;
        }
    }

    public byte[]? CustomSectionContents(string name)
    {
        foreach (var (id, sectionName, payload) in Sections)
        {
            if (id != 0 || sectionName != name)
                continue;
            var reader = new WasmReader(payload);
            reader.Name();
            return reader.Take(payload.Length - reader.Position);
        }
        return null;
    }

    private void Parse(byte id, byte[] payload)
    {
        var reader = new WasmReader(payload);
        switch (id)
        {
            case TypeSection:
                for (var count = reader.U32(); count > 0; count--)
                {
                    var form = reader.Byte();
                    if (form != 0x60)
                        throw WasmReader.Invalid(
                            $"has a type of form 0x{form:x2}; feature lowering supports only function types");
                    var parameters = ValTypes(reader);
                    Types.Add(new(parameters, ValTypes(reader)));
                }
                break;
            case ImportSection:
                for (var count = reader.U32(); count > 0; count--)
                {
                    var module = reader.Name();
                    var name = reader.Name();
                    var kind = reader.Byte();
                    var start = reader.Position;
                    switch (kind)
                    {
                        case 0:
                            FunctionTypes.Add(reader.U32());
                            ImportedFunctions++;
                            break;
                        case 1:
                            TableTypes.Add(reader.ValType());
                            TableIs64.Add(Limits(reader));
                            break;
                        case 2:
                            MemoryIs64.Add(Limits(reader));
                            break;
                        case 3:
                            GlobalTypes.Add(reader.ValType());
                            reader.Byte();
                            ImportedGlobals++;
                            break;
                        case 4:
                            reader.Byte();
                            TagTypes.Add(reader.U32());
                            break;
                        default:
                            throw WasmReader.Invalid($"has an import of unknown kind {kind}");
                    }
                    Imports.Add(new(module, name, kind, payload[start..reader.Position]));
                }
                break;
            case FunctionSection:
                for (var count = reader.U32(); count > 0; count--)
                    FunctionTypes.Add(reader.U32());
                break;
            case TableSection:
                for (var count = reader.U32(); count > 0; count--)
                {
                    if (reader.Peek() == 0x40)
                        throw WasmReader.Invalid("has a table with an initializer, which feature lowering does not support");
                    TableTypes.Add(reader.ValType());
                    TableIs64.Add(Limits(reader));
                }
                break;
            case MemorySection:
                for (var count = reader.U32(); count > 0; count--)
                    MemoryIs64.Add(Limits(reader));
                break;
            case GlobalSection:
                for (var count = reader.U32(); count > 0; count--)
                {
                    var type = reader.ValType();
                    var mutable = reader.Byte() != 0;
                    var start = reader.Position;
                    SkipConstantExpression(reader);
                    GlobalTypes.Add(type);
                    Globals.Add(new(type, mutable, payload[start..reader.Position]));
                }
                break;
            case ExportSection:
                for (var count = reader.U32(); count > 0; count--)
                {
                    var name = reader.Name();
                    var kind = reader.Byte();
                    Exports.Add(new(name, kind, reader.U32()));
                }
                break;
            case CodeSection:
                for (var count = reader.U32(); count > 0; count--)
                {
                    var size = checked((int)reader.U32());
                    var body = reader.Take(size);
                    var bodyReader = new WasmReader(body);
                    var locals = new List<WasmValType>();
                    for (var groups = bodyReader.U32(); groups > 0; groups--)
                    {
                        var repeat = bodyReader.U32();
                        var type = bodyReader.ValType();
                        if (locals.Count + (long)repeat > 50000)
                            throw WasmReader.Invalid("declares more than 50000 locals in one function");
                        for (var local = 0u; local < repeat; local++)
                            locals.Add(type);
                    }
                    Bodies.Add(new(locals, body, bodyReader.Position));
                }
                break;
            case TagSection:
                for (var count = reader.U32(); count > 0; count--)
                {
                    reader.Byte();
                    TagTypes.Add(reader.U32());
                }
                break;
        }
    }

    private static List<WasmValType> ValTypes(WasmReader reader)
    {
        var types = new List<WasmValType>();
        for (var count = reader.U32(); count > 0; count--)
            types.Add(reader.ValType());
        return types;
    }

    // Reads limits and returns whether they are 64-bit.
    private static bool Limits(WasmReader reader)
    {
        var flags = reader.Byte();
        reader.U64();
        if ((flags & 1) != 0)
            reader.U64();
        if ((flags & 0x08) != 0)
            reader.U32();
        return (flags & 0x04) != 0;
    }

    private static void SkipConstantExpression(WasmReader reader)
    {
        while (true)
        {
            var instruction = WasmInstruction.Read(reader);
            if (instruction.Op == 0x0B)
                return;
        }
    }

    private byte[] WriteTypes()
    {
        var writer = new WasmWriter().U32((uint)Types.Count);
        foreach (var type in Types)
        {
            writer.Byte(0x60).U32((uint)type.Parameters.Count);
            foreach (var parameter in type.Parameters)
                writer.ValType(parameter);
            writer.U32((uint)type.Results.Count);
            foreach (var result in type.Results)
                writer.ValType(result);
        }
        return writer.ToArray();
    }

    private byte[] WriteGlobals()
    {
        var writer = new WasmWriter().U32((uint)Globals.Count);
        foreach (var global in Globals)
            writer.ValType(global.Type).Byte(global.Mutable ? (byte)1 : (byte)0).Bytes(global.Initializer);
        return writer.ToArray();
    }

    private byte[] WriteFunctions()
    {
        var writer = new WasmWriter().U32((uint)(FunctionTypes.Count - ImportedFunctions));
        for (var function = ImportedFunctions; function < FunctionTypes.Count; function++)
            writer.U32(FunctionTypes[function]);
        return writer.ToArray();
    }

    private byte[] WriteCode()
    {
        var writer = new WasmWriter().U32((uint)Bodies.Count);
        foreach (var body in Bodies)
            writer.U32((uint)body.Bytes.Length).Bytes(body.Bytes);
        return writer.ToArray();
    }

    public static byte[] EncodeBody(List<WasmValType> locals, byte[] instructions)
    {
        var groups = new List<(WasmValType Type, uint Count)>();
        foreach (var local in locals)
        {
            if (groups.Count > 0 && groups[^1].Type == local)
                groups[^1] = (local, groups[^1].Count + 1);
            else
                groups.Add((local, 1));
        }
        var writer = new WasmWriter().U32((uint)groups.Count);
        foreach (var (type, count) in groups)
            writer.U32(count).ValType(type);
        return writer.Bytes(instructions).ToArray();
    }
}
