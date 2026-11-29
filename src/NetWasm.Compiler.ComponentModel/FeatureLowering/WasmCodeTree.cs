// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System.Collections.Generic;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

internal sealed class WasmHandler(byte op, uint tag, List<WasmNode> body)
{
    // 0x07 (catch) or 0x19 (catch_all).
    public byte Op { get; } = op;
    public uint Tag { get; } = tag;
    public List<WasmNode> Body { get; set; } = body;
}

/// <summary>
/// One instruction of a function body. Structured instructions own their bodies, and branch
/// targets are the frames they name rather than relative depths, so passes can add and remove
/// frames and the body is re-encoded with the depths that result.
/// </summary>
internal sealed class WasmNode
{
    // The frame of the function body itself.
    public static readonly WasmNode Function = new() { Op = -1 };

    public int Op;
    // The whole encoding of a leaf instruction that names no label.
    public byte[]? Raw;
    public WasmInstruction? Instruction;
    public WasmBlockType Block;
    public List<WasmNode>? Body;
    public List<WasmNode>? Else;
    public List<WasmHandler>? Handlers;
    // Label targets: br, br_if, br_on_null and br_on_non_null have one; br_table one per label;
    // try_table one per catch; rethrow names its try; delegate names its target.
    public WasmNode[]? Targets;
    public WasmCatch[]? Catches;
    public bool Delegates;

    public bool IsStructured => Op is 0x02 or 0x03 or 0x04 or 0x06 or 0x1F;

    public static WasmNode Leaf(byte[] raw, int op) => new() { Op = op, Raw = raw };

    public static WasmNode Branch(int op, WasmNode target) => new() { Op = op, Targets = [target] };

    public static WasmNode Structured(int op, WasmBlockType block, List<WasmNode> body) =>
        new() { Op = op, Block = block, Body = body };
}

internal static class WasmCodeTree
{
    public static List<WasmNode> Parse(byte[] bytes, int start)
    {
        var reader = new WasmReader(bytes, start);
        var frames = new List<WasmNode> { WasmNode.Function };
        var body = ParseSequence(reader, bytes, frames, out var terminator);
        if (terminator.Op != 0x0B || !reader.AtEnd)
            throw WasmReader.Invalid("has a function body that does not end where its code ends");
        return body;
    }

    public static byte[] Encode(List<WasmNode> body)
    {
        var writer = new WasmWriter();
        var frames = new List<WasmNode> { WasmNode.Function };
        EncodeSequence(writer, body, frames);
        writer.Byte(0x0B);
        return writer.ToArray();
    }

    private static List<WasmNode> ParseSequence(
        WasmReader reader, byte[] bytes, List<WasmNode> frames, out WasmInstruction terminator)
    {
        var sequence = new List<WasmNode>();
        while (true)
        {
            var instruction = WasmInstruction.Read(reader);
            switch (instruction.Op)
            {
                case 0x0B: case 0x05: case 0x07: case 0x19: case 0x18:
                    terminator = instruction;
                    return sequence;
            }
            var node = new WasmNode { Op = instruction.Op, Instruction = instruction, Block = instruction.Block };
            switch (instruction.Op)
            {
                case 0x02: case 0x03:
                    frames.Add(node);
                    node.Body = ParseSequence(reader, bytes, frames, out var end);
                    frames.RemoveAt(frames.Count - 1);
                    Expect(end, 0x0B);
                    break;
                case 0x04:
                    frames.Add(node);
                    node.Body = ParseSequence(reader, bytes, frames, out var thenEnd);
                    if (thenEnd.Op == 0x05)
                    {
                        node.Else = ParseSequence(reader, bytes, frames, out var elseEnd);
                        Expect(elseEnd, 0x0B);
                    }
                    else
                        Expect(thenEnd, 0x0B);
                    frames.RemoveAt(frames.Count - 1);
                    break;
                case 0x1F:
                    node.Catches = instruction.Catches;
                    node.Targets = new WasmNode[instruction.Catches!.Length];
                    for (var clause = 0; clause < node.Targets.Length; clause++)
                        node.Targets[clause] = Resolve(frames, instruction.Catches[clause].Label);
                    frames.Add(node);
                    node.Body = ParseSequence(reader, bytes, frames, out var tryEnd);
                    frames.RemoveAt(frames.Count - 1);
                    Expect(tryEnd, 0x0B);
                    break;
                case 0x06:
                    {
                        frames.Add(node);
                        node.Body = ParseSequence(reader, bytes, frames, out var next);
                        node.Handlers = [];
                        while (next.Op is 0x07 or 0x19)
                        {
                            var handlerBody = ParseSequence(reader, bytes, frames, out var following);
                            node.Handlers.Add(new((byte)next.Op, next.Index, handlerBody));
                            next = following;
                        }
                        frames.RemoveAt(frames.Count - 1);
                        if (next.Op == 0x18)
                        {
                            if (node.Handlers.Count != 0)
                                throw WasmReader.Invalid("has a try with both catch clauses and a delegate");
                            node.Delegates = true;
                            node.Targets = [Resolve(frames, next.Index)];
                        }
                        else
                            Expect(next, 0x0B);
                        break;
                    }
                case 0x0C: case 0x0D: case 0xD5: case 0xD6:
                    node.Targets = [Resolve(frames, instruction.Index)];
                    break;
                case 0x0E:
                    node.Targets = new WasmNode[instruction.Labels!.Length];
                    for (var label = 0; label < node.Targets.Length; label++)
                        node.Targets[label] = Resolve(frames, instruction.Labels[label]);
                    break;
                case 0x09:
                    node.Targets = [Resolve(frames, instruction.Index)];
                    if (node.Targets[0].Op != 0x06)
                        throw WasmReader.Invalid("has a rethrow that does not name a try");
                    break;
                default:
                    node.Raw = bytes[instruction.Start..instruction.End];
                    break;
            }
            sequence.Add(node);
        }
    }

    private static void Expect(WasmInstruction instruction, int op)
    {
        if (instruction.Op != op)
            throw WasmReader.Invalid($"has a misplaced instruction 0x{instruction.Op:x2} at byte {instruction.Start}");
    }

    private static WasmNode Resolve(List<WasmNode> frames, uint depth)
    {
        if (depth >= frames.Count)
            throw WasmReader.Invalid($"has a branch to label {depth}, outside its function");
        return frames[frames.Count - 1 - (int)depth];
    }

    private static uint Depth(List<WasmNode> frames, WasmNode target)
    {
        for (var index = frames.Count - 1; index >= 0; index--)
        {
            if (ReferenceEquals(frames[index], target))
                return (uint)(frames.Count - 1 - index);
        }
        throw new System.InvalidOperationException("A lowered branch names a frame that does not enclose it.");
    }

    private static void EncodeSequence(WasmWriter writer, List<WasmNode> sequence, List<WasmNode> frames)
    {
        foreach (var node in sequence)
        {
            if (node.Raw is not null)
            {
                writer.Bytes(node.Raw);
                continue;
            }
            switch (node.Op)
            {
                case 0x02: case 0x03:
                    writer.Byte((byte)node.Op);
                    node.Block.Write(writer);
                    frames.Add(node);
                    EncodeSequence(writer, node.Body!, frames);
                    frames.RemoveAt(frames.Count - 1);
                    writer.Byte(0x0B);
                    break;
                case 0x04:
                    writer.Byte(0x04);
                    node.Block.Write(writer);
                    frames.Add(node);
                    EncodeSequence(writer, node.Body!, frames);
                    if (node.Else is not null)
                    {
                        writer.Byte(0x05);
                        EncodeSequence(writer, node.Else, frames);
                    }
                    frames.RemoveAt(frames.Count - 1);
                    writer.Byte(0x0B);
                    break;
                case 0x1F:
                    writer.Byte(0x1F);
                    node.Block.Write(writer);
                    writer.U32((uint)node.Catches!.Length);
                    for (var clause = 0; clause < node.Catches.Length; clause++)
                    {
                        var handler = node.Catches[clause];
                        writer.Byte(handler.Kind);
                        if (handler.HasTag)
                            writer.U32(handler.Tag);
                        writer.U32(Depth(frames, node.Targets![clause]));
                    }
                    frames.Add(node);
                    EncodeSequence(writer, node.Body!, frames);
                    frames.RemoveAt(frames.Count - 1);
                    writer.Byte(0x0B);
                    break;
                case 0x06:
                    writer.Byte(0x06);
                    node.Block.Write(writer);
                    frames.Add(node);
                    EncodeSequence(writer, node.Body!, frames);
                    foreach (var handler in node.Handlers ?? [])
                    {
                        writer.Byte(handler.Op);
                        if (handler.Op == 0x07)
                            writer.U32(handler.Tag);
                        EncodeSequence(writer, handler.Body, frames);
                    }
                    frames.RemoveAt(frames.Count - 1);
                    if (node.Delegates)
                        writer.Byte(0x18).U32(Depth(frames, node.Targets![0]));
                    else
                        writer.Byte(0x0B);
                    break;
                case 0x0C: case 0x0D: case 0xD5: case 0xD6: case 0x09:
                    writer.Byte((byte)node.Op).U32(Depth(frames, node.Targets![0]));
                    break;
                case 0x0E:
                    writer.Byte(0x0E).U32((uint)(node.Targets!.Length - 1));
                    foreach (var target in node.Targets)
                        writer.U32(Depth(frames, target));
                    break;
                default:
                    throw new System.InvalidOperationException($"Lowered instruction 0x{node.Op:x} has no encoding.");
            }
        }
    }
}
