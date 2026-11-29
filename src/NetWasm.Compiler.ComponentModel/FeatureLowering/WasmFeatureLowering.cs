// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;

namespace NetWasm.Compiler.ComponentModel.FeatureLowering;

/// <summary>Which WebAssembly features a link removes from the core module it produces.</summary>
/// <param name="NoSimd">Replace every SIMD instruction and v128 value with scalar code.</param>
/// <param name="LegacyExceptionHandling">
/// Use the legacy exception-handling instructions (try, catch, rethrow) instead of try_table and
/// throw_ref.
/// </param>
public sealed record WasmFeatureLoweringOptions(bool NoSimd = false, bool LegacyExceptionHandling = false)
{
    public static WasmFeatureLoweringOptions None { get; } = new();

    public bool IsEmpty => !NoSimd && !LegacyExceptionHandling;
}

/// <summary>Rewrites a merged core module so it uses only the features its options allow.</summary>
public static class WasmFeatureLowering
{
    // The code tree is built and walked recursively, as deep as the module's blocks nest.
    private const int StackSize = 256 * 1024 * 1024;

    public static void Lower(string inputPath, string outputPath, WasmFeatureLoweringOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var samePath = string.Equals(
            Path.GetFullPath(inputPath), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase);
        if (options.IsEmpty)
        {
            if (!samePath)
                File.Copy(inputPath, outputPath, overwrite: true);
            return;
        }
        var source = File.ReadAllBytes(inputPath);
        var lowered = Lower(source, options);
        if (lowered != source || !samePath)
            File.WriteAllBytes(outputPath, lowered);
    }

    public static byte[] Lower(byte[] source, WasmFeatureLoweringOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        if (options.IsEmpty)
            return source;
        byte[]? result = null;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(
            () =>
            {
                try
                {
                    result = LowerOnThisThread(source, options);
                }
                catch (Exception exception)
                {
                    failure = ExceptionDispatchInfo.Capture(exception);
                }
            },
            StackSize);
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result!;
    }

    // Confirms that a linked core module, as the optimizer wrote it, uses none of the features
    // the options remove.
    public static void Verify(string path, WasmFeatureLoweringOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.IsEmpty)
            return;
        var module = WasmLoweringModule.Read(File.ReadAllBytes(path));
        if (options.NoSimd &&
            (module.Types.Any(type => type.Mentions(value => value.IsV128)) ||
             module.GlobalTypes.Any(type => type.IsV128) ||
             module.Bodies.Any(body => body.Locals.Any(local => local.IsV128))))
            throw ComponentException.Invalid("the linked core module has a v128 value although NetWasmNoSimd is set");
        foreach (var body in module.Bodies)
        {
            var reader = new WasmReader(body.Bytes, body.CodeStart);
            while (!reader.AtEnd)
            {
                var instruction = WasmInstruction.Read(reader);
                if (options.NoSimd && instruction.IsSimd)
                    throw ComponentException.Invalid(
                        "the linked core module has a SIMD instruction although NetWasmNoSimd is set");
                if (options.LegacyExceptionHandling && instruction.Op is 0x1F or 0x0A)
                    throw ComponentException.Invalid(
                        "the linked core module has try_table or throw_ref although NetWasmLegacyEh is set");
            }
        }
    }

    private static byte[] LowerOnThisThread(byte[] source, WasmFeatureLoweringOptions options)
    {
        var module = WasmLoweringModule.Read(source);
        var changedFunctions = new HashSet<int>();
        var changed = false;
        var typesChanged = false;
        var globalsChanged = false;
        if (options.LegacyExceptionHandling)
            changed |= WasmLegacyExceptionLowering.Apply(module, changedFunctions);
        if (options.NoSimd)
        {
            changed |= WasmSimdScalarizer.Apply(module, changedFunctions, out typesChanged, out globalsChanged);
            changed |= RemoveTargetFeature(module, "simd128");
        }
        if (!changed)
            return source;
        if (changedFunctions.Count > 0)
        {
            FilterNames(module, changedFunctions);
            FilterInlineHints(module, changedFunctions);
        }
        return module.Write(typesChanged, globalsChanged, changedFunctions.Count > 0 || module.Bodies.Any(body => body.Changed));
    }

    // Local and label names index into a body's locals and blocks, which lowering renumbers.
    private static void FilterNames(WasmLoweringModule module, HashSet<int> changedFunctions)
    {
        var contents = module.CustomSectionContents("name");
        if (contents is null)
            return;
        var reader = new WasmReader(contents);
        var output = new WasmWriter();
        while (!reader.AtEnd)
        {
            var id = reader.Byte();
            var payload = reader.Take(checked((int)reader.U32()));
            if (id is 2 or 3)
                payload = FilterIndirectNames(payload, changedFunctions);
            output.Byte(id).U32((uint)payload.Length).Bytes(payload);
        }
        module.ReplaceCustomSection("name", output.ToArray());
    }

    private static byte[] FilterIndirectNames(byte[] payload, HashSet<int> changedFunctions)
    {
        var reader = new WasmReader(payload);
        var count = reader.U32();
        var kept = new List<byte[]>();
        for (var entry = 0u; entry < count; entry++)
        {
            var start = reader.Position;
            var function = reader.U32();
            var names = reader.U32();
            for (var name = 0u; name < names; name++)
            {
                reader.U32();
                reader.Name();
            }
            if (!changedFunctions.Contains((int)function))
                kept.Add(payload[start..reader.Position]);
        }
        var output = new WasmWriter().U32((uint)kept.Count);
        foreach (var entry in kept)
            output.Bytes(entry);
        return output.ToArray();
    }

    // Hints at an offset name a call inside the body, which lowering moves; the hint at offset 0
    // describes the function itself and still holds.
    private static void FilterInlineHints(WasmLoweringModule module, HashSet<int> changedFunctions)
    {
        const string Name = "binaryen.inline";
        var contents = module.CustomSectionContents(Name);
        if (contents is null)
            return;
        var reader = new WasmReader(contents);
        var functions = reader.U32();
        var kept = new List<byte[]>();
        for (var entry = 0u; entry < functions; entry++)
        {
            var function = reader.U32();
            var annotations = reader.U32();
            var retained = new List<byte[]>();
            for (var annotation = 0u; annotation < annotations; annotation++)
            {
                var start = reader.Position;
                var offset = reader.U32();
                reader.Take(checked((int)reader.U32()));
                if (offset == 0 || !changedFunctions.Contains((int)function))
                    retained.Add(contents[start..reader.Position]);
            }
            if (retained.Count == 0)
                continue;
            var written = new WasmWriter().U32(function).U32((uint)retained.Count);
            foreach (var annotation in retained)
                written.Bytes(annotation);
            kept.Add(written.ToArray());
        }
        if (kept.Count == 0)
        {
            module.ReplaceCustomSection(Name, null);
            return;
        }
        var output = new WasmWriter().U32((uint)kept.Count);
        foreach (var entry in kept)
            output.Bytes(entry);
        module.ReplaceCustomSection(Name, output.ToArray());
    }

    private static bool RemoveTargetFeature(WasmLoweringModule module, string feature)
    {
        const string Name = "target_features";
        var contents = module.CustomSectionContents(Name);
        if (contents is null)
            return false;
        var reader = new WasmReader(contents);
        var count = reader.U32();
        var kept = new List<(byte Prefix, string Name)>();
        for (var entry = 0u; entry < count; entry++)
        {
            var prefix = reader.Byte();
            var name = reader.Name();
            if (name != feature)
                kept.Add((prefix, name));
        }
        if (kept.Count == count)
            return false;
        var output = new WasmWriter().U32((uint)kept.Count);
        foreach (var (prefix, name) in kept)
            output.Byte(prefix).Bytes(new WasmWriter().Name(name).ToArray());
        module.ReplaceCustomSection(Name, output.ToArray());
        return true;
    }
}
