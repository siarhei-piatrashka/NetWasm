// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using NetWasm.Compiler.ComponentModel.WasiPreview1;

namespace NetWasm.Compiler.ComponentModel.Tests;

public sealed class WasiPreview1Tests
{
    // (module (memory (export "mem") 1) (tag $t (param i32))
    //   "simd": i32x4.add + extract_lane, "shuffle": i8x16.shuffle,
    //   "caught"/"caught_all": try_table with catch/catch_all, plus a custom "note" section)
    private const string SimdAndTryTableModule =
        "0061736D01000000010E0360017F006000017F60017F017F0305040101020105030100010D03010000072E05036D656D02000473" +
        "696D6400000773687566666C6500010663617567687400020A6361756768745F616C6C00030A8F01042C00FD0C01000000020000" +
        "000300000004000000FD0C0A000000140000001E00000028000000FDAE01FD1B020B3B00FD0C000102030405060708090A0B0C0D" +
        "0E0FFD0C101112131415161718191A1B1C1D1E1FFD0D1F001E011D021C031B041A0519061807FD1B010B1200027F1F4001000000" +
        "200008000B417F0B0B110002401F40010200410508000B0B41070B0006046E6F7465780018046E616D65030B0202010001620301" +
        "0001620B0401000174";

    [Fact]
    public void RenameImportsPointsFunctionImportsAtTheAdapter()
    {
        var module = ModuleWithImports(("wasi:cli/stdout@0.3.2", "get-stdout", 0x00));

        var (renamed, imports) = WasiPreview1Adapter.RenameImports(module);

        var import = Assert.Single(imports);
        Assert.Equal("wasi:cli/stdout@0.3.2", import.Module);
        Assert.Equal("get-stdout", import.Name);
        Assert.Equal([(WasiPreview1Adapter.AdapterModule, import.Field)], ReadImports(renamed));
    }

    [Fact]
    public void RenameImportsRejectsNonFunctionImports()
    {
        var module = ModuleWithImports(("env", "table", 0x01));

        var error = Assert.ThrowsAny<Exception>(() => WasiPreview1Adapter.RenameImports(module));

        Assert.Contains("'env' 'table'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdapterRejectsImportsItCannotServe()
    {
        var (_, imports) = WasiPreview1Adapter.RenameImports(
            ModuleWithImports(("cm32p2|wasi:sockets/tcp@0.3", "connect", 0x00)));

        var error = Assert.ThrowsAny<Exception>(() => WasiPreview1Adapter.Text(imports));

        Assert.Contains("'cm32p2|wasi:sockets/tcp@0.3' 'connect'", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LowererRemovesSimdAndTryTableAndKeepsOnlySelectedExports()
    {
        var module = Convert.FromHexString(SimdAndTryTableModule);

        var lowered = WasiPreview1ModuleLowerer.Lower(
            module,
            [
                new WasiPreview1Export(WasiPreview1Export.Memory, "mem", "memory"),
                new WasiPreview1Export(WasiPreview1Export.Function, "caught", "_start"),
            ]);

        var sections = ReadSections(lowered);
        Assert.DoesNotContain(sections, section => section.Id == 0);
        var types = sections.Single(section => section.Id == 1).Payload;
        Assert.DoesNotContain((byte)0x7B, types);
        Assert.Equal(["memory", "_start"], ReadExportNames(sections.Single(section => section.Id == 7).Payload));
    }

    [Fact]
    public void RequirePreview1ImportsRejectsOtherHosts()
    {
        WasiPreview1ModuleConverter.RequirePreview1Imports(
            ModuleWithImports(("wasi_snapshot_preview1", "proc_exit", 0x00)));

        var error = Assert.ThrowsAny<Exception>(() => WasiPreview1ModuleConverter.RequirePreview1Imports(
            ModuleWithImports(("wasi:cli/stdout@0.3.2", "get-stdout", 0x00))));

        Assert.Contains("'wasi:cli/stdout@0.3.2' 'get-stdout'", error.Message, StringComparison.Ordinal);
    }

    private static byte[] ModuleWithImports(params (string Module, string Name, byte Kind)[] imports)
    {
        var type = new WasiPreview1Writer().U32(1).Byte(0x60).U32(0).U32(1).Byte(0x7F);
        var payload = new WasiPreview1Writer().U32((uint)imports.Length);
        foreach (var (module, name, kind) in imports)
        {
            payload.Name(module).Name(name).Byte(kind);
            if (kind == 0x00)
            {
                payload.U32(0);
            }
            else
            {
                payload.Byte(0x70).Byte(0x00).U32(0);
            }
        }
        return new WasiPreview1Writer()
            .Bytes([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00])
            .Section(1, type)
            .Section(2, payload)
            .ToArray();
    }

    private static List<(byte Id, byte[] Payload)> ReadSections(byte[] module)
    {
        Assert.Equal([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00], module[..8]);
        var reader = new WasiPreview1Reader(module, 8, module.Length);
        var sections = new List<(byte, byte[])>();
        while (!reader.AtEnd)
        {
            var id = reader.Byte();
            var size = checked((int)reader.U32());
            sections.Add((id, reader.Span(size).ToArray()));
        }
        return sections;
    }

    private static List<(string Module, string Name)> ReadImports(byte[] module)
    {
        var reader = new WasiPreview1Reader(ReadSections(module).Single(section => section.Id == 2).Payload);
        var imports = new List<(string, string)>();
        for (var count = reader.U32(); count > 0; count--)
        {
            imports.Add((reader.Name(), reader.Name()));
            reader.Byte();
            reader.U32();
        }
        return imports;
    }

    private static List<string> ReadExportNames(byte[] payload)
    {
        var reader = new WasiPreview1Reader(payload);
        var names = new List<string>();
        for (var count = reader.U32(); count > 0; count--)
        {
            names.Add(reader.Name());
            reader.Byte();
            reader.U32();
        }
        return names;
    }
}
