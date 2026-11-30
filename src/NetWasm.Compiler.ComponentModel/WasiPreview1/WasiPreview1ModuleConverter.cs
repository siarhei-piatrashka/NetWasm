// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetWasm.Compiler.ComponentModel.Merging;
using NetWasm.Compiler.ComponentModel.Node;

namespace NetWasm.Compiler.ComponentModel.WasiPreview1;

public interface IWasiPreview1ModuleConverter
{
    // Turns a linked WASI 0.3 program module into a WASI Preview 1 command module.
    void Convert(string linkedModulePath, string outputPath, string temporaryDirectory, FinalWasmOptimization optimization);
}

/// <summary>
/// Produces a WASI Preview 1 (<c>wasi_snapshot_preview1</c>) command module from a linked
/// program, for engines such as WAMR that run neither components nor SIMD: the program's
/// WASI 0.3 imports are served by a merged adapter, SIMD and try_table are lowered, and the
/// result exports only <c>memory</c> and <c>_start</c>.
/// </summary>
public sealed class WasiPreview1ModuleConverter(
    IByteFileReader reader,
    IByteFileWriter writer,
    IWasmTextModuleWriter text,
    IWasmCoreModuleMerger merger,
    IBinaryenToolRunner binaryen,
    IComponentPackageOperationRunner operations) : IWasiPreview1ModuleConverter
{
    internal const string ImportModule = "wasi_snapshot_preview1";

    // Exceptions stay in the legacy encoding, which WAMR runs; SIMD stays off.
    internal const string ValidationFeatures = "wasm2,exceptions,legacy-exceptions,-simd";

    private readonly IByteFileReader _reader = reader ?? throw new ArgumentNullException(nameof(reader));
    private readonly IByteFileWriter _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    private readonly IWasmTextModuleWriter _text = text ?? throw new ArgumentNullException(nameof(text));
    private readonly IWasmCoreModuleMerger _merger = merger ?? throw new ArgumentNullException(nameof(merger));
    private readonly IBinaryenToolRunner _binaryen = binaryen ?? throw new ArgumentNullException(nameof(binaryen));
    private readonly IComponentPackageOperationRunner _operations = operations ??
        throw new ArgumentNullException(nameof(operations));

    public void Convert(
        string linkedModulePath, string outputPath, string temporaryDirectory, FinalWasmOptimization optimization)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkedModulePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(temporaryDirectory);

        var (program, imports) = WasiPreview1Adapter.RenameImports(_reader.Read(linkedModulePath));
        var adapterPath = Path.Combine(temporaryDirectory, "wasip1-adapter.wasm");
        _text.Write(WasiPreview1Adapter.Text(imports), adapterPath);
        var merged = _merger.Merge(
        [
            new(WasiPreview1Adapter.AppModule, program),
            new(WasiPreview1Adapter.AdapterModule, _reader.Read(adapterPath)),
        ]);
        var lowered = WasiPreview1ModuleLowerer.Lower(merged,
        [
            new(WasiPreview1Export.Memory, WasiPreview1Adapter.MemoryExport, "memory"),
            new(WasiPreview1Export.Function, WasiPreview1Adapter.StartExport, WasiPreview1Adapter.StartExport),
        ]);
        var loweredPath = Path.Combine(temporaryDirectory, "wasip1-lowered.wasm");
        _writer.Write(loweredPath, lowered);

        var resultPath = loweredPath;
        if (OptimizationFlag(optimization) is { } flag)
        {
            resultPath = Path.Combine(temporaryDirectory, "wasip1-optimized.wasm");
            var result = _binaryen.Run(BinaryenToolIds.WasmOpt,
            [
                loweredPath,
                flag,
                "--strip-debug",
                "--enable-sign-ext",
                "--enable-mutable-globals",
                "--enable-exception-handling",
                "--enable-reference-types",
                "--enable-multivalue",
                "--enable-bulk-memory",
                "--enable-nontrapping-float-to-int",
                "--output",
                resultPath,
            ]);
            if (result.ExitCode != 0)
            {
                throw ComponentException.Tool(
                    "wasm-opt failed to optimize the WASI Preview 1 module: " + result.FailureDescription);
            }
        }
        _operations.Run(["validate", resultPath, "--features", ValidationFeatures], "validate WASI Preview 1 module");
        var module = _reader.Read(resultPath);
        RequirePreview1Imports(module);
        _writer.Write(outputPath, module);
    }

    private static string? OptimizationFlag(FinalWasmOptimization optimization) => optimization switch
    {
        FinalWasmOptimization.None or FinalWasmOptimization.O0 => null,
        FinalWasmOptimization.O1 => "-O1",
        FinalWasmOptimization.O2 => "-O2",
        FinalWasmOptimization.O3 => "-O3",
        FinalWasmOptimization.Os => "-Os",
        FinalWasmOptimization.Oz => "-Oz",
        _ => throw new ArgumentOutOfRangeException(nameof(optimization)),
    };

    // Every import left after the merge must come from the WASI Preview 1 host.
    internal static void RequirePreview1Imports(byte[] module)
    {
        var reader = new WasiPreview1Reader(module, 8, module.Length);
        var foreign = new List<string>();
        while (!reader.AtEnd)
        {
            var id = reader.Byte();
            var size = checked((int)reader.U32());
            var start = reader.Position;
            reader.Span(size);
            if (id != 2)
            {
                continue;
            }
            var section = new WasiPreview1Reader(module, start, start + size);
            var count = section.U32();
            for (var index = 0u; index < count; index++)
            {
                var importModule = section.Name();
                var name = section.Name();
                if (section.Byte() != WasiPreview1Import.Function)
                {
                    foreign.Add($"'{importModule}' '{name}'");
                    break;
                }
                section.U32();
                if (importModule != ImportModule)
                {
                    foreign.Add($"'{importModule}' '{name}'");
                }
            }
        }
        if (foreign.Count > 0)
        {
            throw ComponentException.Invalid(
                "WASI Preview 1 module imports from outside wasi_snapshot_preview1: " +
                string.Join(", ", foreign.Distinct(StringComparer.Ordinal)));
        }
    }
}
