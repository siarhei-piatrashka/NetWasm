// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System.Collections.Generic;
using System.Linq;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

/// <summary>
/// Rewrites the exception-handling instructions of the current proposal (try_table, throw_ref)
/// into the legacy ones (try, catch, catch_all, rethrow).
/// </summary>
/// <remarks>
/// A try_table whose catch clauses name no exnref becomes a try whose handlers branch where the
/// clauses did. exnref is kept only in the one shape the compiler emits to run cleanup and
/// rethrow:
/// <code>
/// block (result exnref)
///   try_table (catch_all_ref 0) B end
///   X                      ;; leaves by a branch
/// end
/// Y                        ;; cleanup, which leaves the stack as it found it
/// throw_ref
/// </code>
/// which becomes <c>try B catch_all Y rethrow 0 end X</c>. Any other use of exnref is reported.
/// </remarks>
internal static class WasmLegacyExceptionLowering
{
    public static bool Apply(WasmLoweringModule module, ISet<int> changedFunctions)
    {
        if (module.Types.Any(type => type.Mentions(value => value.IsExnRef)) ||
            module.GlobalTypes.Any(type => type.IsExnRef) || module.TableTypes.Any(type => type.IsExnRef))
            throw Unsupported("declares an exnref type, global or table");

        var changed = false;
        for (var body = 0; body < module.Bodies.Count; body++)
        {
            var function = module.Bodies[body];
            if (!UsesModernExceptions(function.Bytes, function.CodeStart))
                continue;
            if (function.Locals.Any(local => local.IsExnRef))
                throw Unsupported("has an exnref local");

            var index = module.ImportedFunctions + body;
            var locals = module.FunctionType((uint)index).Parameters.Concat(function.Locals).ToList();
            var effects = new WasmStackEffects(module, module.Types, locals);
            var tree = WasmCodeTree.Parse(function.Bytes, function.CodeStart);
            Lower(tree, effects);
            var code = WasmCodeTree.Encode(tree);
            function.Bytes = WasmLoweringModule.EncodeBody(function.Locals, code);
            function.CodeStart = function.Bytes.Length - code.Length;
            function.Changed = true;
            changedFunctions.Add(index);
            changed = true;
        }
        return changed;
    }

    private static bool UsesModernExceptions(byte[] bytes, int start)
    {
        var reader = new WasmReader(bytes, start);
        while (!reader.AtEnd)
        {
            var instruction = WasmInstruction.Read(reader);
            if (instruction.Op is 0x1F or 0x0A)
                return true;
        }
        return false;
    }

    private static void Lower(List<WasmNode> sequence, WasmStackEffects effects)
    {
        for (var index = 0; index < sequence.Count; index++)
        {
            var node = sequence[index];
            if (node.Op == 0x0A)
                throw Unsupported("has a throw_ref outside the cleanup shape feature lowering rewrites");
            if (node.Op == 0x02 && TryCleanup(sequence, index, effects))
            {
                node = sequence[index];
                // The cleanup became a try followed by the code that ran after the try_table;
                // that code is lowered as the sequence continues.
            }
            else if (node.Op == 0x1F)
                LowerTryTable(node);
            LowerChildren(node, effects);
        }
    }

    private static void LowerChildren(WasmNode node, WasmStackEffects effects)
    {
        if (node.Body is not null)
            Lower(node.Body, effects);
        if (node.Else is not null)
            Lower(node.Else, effects);
        foreach (var handler in node.Handlers ?? [])
            Lower(handler.Body, effects);
    }

    private static void LowerTryTable(WasmNode node)
    {
        var handlers = new List<WasmHandler>();
        var tags = new HashSet<uint>();
        for (var clause = 0; clause < node.Catches!.Length; clause++)
        {
            var handler = node.Catches[clause];
            if (handler.Kind is WasmCatch.CatchRefKind or WasmCatch.CatchAllRefKind)
                throw Unsupported("has a try_table catch that keeps the exnref outside the cleanup shape");
            var branch = WasmNode.Branch(0x0C, node.Targets![clause]);
            if (handler.Kind == WasmCatch.CatchAllKind)
            {
                handlers.Add(new(0x19, 0, [branch]));
                break;
            }
            if (tags.Add(handler.Tag))
                handlers.Add(new(0x07, handler.Tag, [branch]));
        }
        if (handlers.Count == 0)
            node.Op = 0x02;
        else
        {
            node.Op = 0x06;
            node.Handlers = handlers;
        }
        node.Catches = null;
        node.Targets = null;
    }

    // Rewrites the cleanup shape that starts with the block at sequence[index].
    private static bool TryCleanup(List<WasmNode> sequence, int index, WasmStackEffects effects)
    {
        var holder = sequence[index];
        if (holder.Block.Kind != WasmBlockTypeKind.Value || !holder.Block.Value.IsExnRef ||
            holder.Body!.Count == 0 || holder.Body[0].Op != 0x1F)
            return false;
        var tryTable = holder.Body[0];
        if (tryTable.Catches!.Length != 1 || tryTable.Catches[0].Kind != WasmCatch.CatchAllRefKind ||
            !ReferenceEquals(tryTable.Targets![0], holder))
            return false;

        var after = holder.Body.Skip(1).ToList();
        if (after.Count == 0 || !WasmStackEffects.Ends(after[^1].Op))
            throw Unsupported("has a catch_all_ref block whose normal path does not leave it");
        var throwAt = sequence.FindIndex(index + 1, node => node.Op == 0x0A);
        if (throwAt < 0)
            throw Unsupported("has a catch_all_ref whose exnref does not reach a throw_ref");
        var cleanup = sequence.GetRange(index + 1, throwAt - index - 1);
        if (!IsBalanced(cleanup, effects))
            throw Unsupported("has cleanup before a throw_ref that consumes the exnref or leaves values");
        tryTable.Targets = null;
        tryTable.Catches = [];
        if (Names(tryTable.Body!, holder) || after.Any(node => Names(node, holder)) ||
            cleanup.Any(node => Names(node, holder)))
            throw Unsupported("has a branch to a catch_all_ref block");

        var handler = new List<WasmNode>(cleanup) { WasmNode.Branch(0x09, tryTable) };
        tryTable.Op = 0x06;
        tryTable.Catches = null;
        tryTable.Handlers = [new(0x19, 0, handler)];

        var replacement = new List<WasmNode> { tryTable };
        replacement.AddRange(after);
        sequence.RemoveRange(index, throwAt - index + 1);
        sequence.InsertRange(index, replacement);
        return true;
    }

    // Whether the instructions leave the operand stack as they found it, never reaching below it.
    private static bool IsBalanced(List<WasmNode> sequence, WasmStackEffects effects)
    {
        var stack = new List<WasmValType>();
        foreach (var node in sequence)
        {
            int pops;
            IReadOnlyList<WasmValType> pushes;
            if (node.IsStructured)
            {
                var (parameters, results) = effects.Block(node.Block);
                pops = parameters.Count + (node.Op == 0x04 ? 1 : 0);
                pushes = results;
            }
            else if (WasmStackEffects.Ends(node.Op) || node.Op is 0x1B or 0x1C)
                return false;
            else if (node.Op == 0x1A)
                (pops, pushes) = (1, []);
            else
                (pops, pushes) = effects.Of(node.Instruction!, stack);
            if (pops > stack.Count)
                return false;
            stack.RemoveRange(stack.Count - pops, pops);
            stack.AddRange(pushes);
        }
        return stack.Count == 0;
    }

    private static bool Names(List<WasmNode> sequence, WasmNode frame) => sequence.Any(node => Names(node, frame));

    private static bool Names(WasmNode node, WasmNode frame) =>
        (node.Targets?.Any(target => ReferenceEquals(target, frame)) ?? false) ||
        (node.Body is not null && Names(node.Body, frame)) ||
        (node.Else is not null && Names(node.Else, frame)) ||
        (node.Handlers?.Any(handler => Names(handler.Body, frame)) ?? false);

    private static Compiler.Core.CompilerException Unsupported(string message) =>
        ComponentException.Invalid(
            "NetWasmLegacyEh cannot lower exception handling: the core module " + message + ".");
}
