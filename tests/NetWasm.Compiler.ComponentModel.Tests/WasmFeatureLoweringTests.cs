// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System.Diagnostics;
using NetWasm.Compiler.ComponentModel.FeatureLowering;

namespace NetWasm.Compiler.ComponentModel.Tests;

public sealed class WasmFeatureLoweringTests
{
    private static readonly WasmFeatureLoweringOptions NoSimd = new(NoSimd: true);
    private static readonly WasmFeatureLoweringOptions LegacyEh = new(LegacyExceptionHandling: true);

    [Fact]
    public void WithoutOptionsTheModuleIsUnchanged()
    {
        var module = SimdModule();

        Assert.Same(module, WasmFeatureLowering.Lower(module, WasmFeatureLoweringOptions.None));
        Assert.Same(module, WasmFeatureLowering.Lower(module, new(NoSimd: false, LegacyExceptionHandling: false)));
    }

    [Fact]
    public void NoSimdReplacesEverySimdInstructionAndValue()
    {
        var module = SimdModule();
        Assert.Throws<NetWasm.Compiler.Core.CompilerException>(() => Verify(module, NoSimd));

        var lowered = WasmFeatureLowering.Lower(module, NoSimd);

        Verify(lowered, NoSimd);
        // Exception handling is a separate option.
        Assert.Same(lowered, WasmFeatureLowering.Lower(lowered, NoSimd));
    }

    [Fact]
    public void LegacyEhReplacesTryTableAndThrowRef()
    {
        var module = ExceptionModule();
        Assert.Throws<NetWasm.Compiler.Core.CompilerException>(() => Verify(module, LegacyEh));

        var lowered = WasmFeatureLowering.Lower(module, LegacyEh);

        Verify(lowered, LegacyEh);
        // SIMD is a separate option: Verify ignores it unless asked.
        Verify(WasmFeatureLowering.Lower(SimdModule(), LegacyEh), LegacyEh);
        Assert.Throws<NetWasm.Compiler.Core.CompilerException>(() => Verify(WasmFeatureLowering.Lower(SimdModule(), LegacyEh), NoSimd));
    }

    [Fact]
    public void LoweredModulesComputeTheSameResults()
    {
        var node = FindOnPath("node");
        if (node is null)
            Assert.Skip("Node.js is not on PATH.");
        var simd = WasmFeatureLowering.Lower(SimdModule(), NoSimd);
        var exceptions = WasmFeatureLowering.Lower(ExceptionModule(), new(NoSimd: true, LegacyExceptionHandling: true));

        // Node.js runs SIMD and legacy exception handling without flags; exnref needs one.
        Assert.Equal(Run(node, SimdModule(), "f", [[5, 7], [-3, 100], [int.MaxValue, 2]]),
            Run(node, simd, "f", [[5, 7], [-3, 100], [int.MaxValue, 2]]));
        Assert.Equal("26,297,-2147483643,", Run(node, simd, "f", [[5, 7], [-3, 100], [int.MaxValue, 2]]));
        Assert.Equal("10,997,", Run(node, exceptions, "g", [[5], [-3]]));
        Assert.Equal("12,2,", Run(node, exceptions, "r", [[5], [-5]]));
    }

    // f(a, b) adds splat(a) to splat(b) * <1, 2, 3, 4>, reverses the lanes with a shuffle through a v128
    // local, and returns lane 1: a + 3b.
    private static byte[] SimdModule()
    {
        byte[] body =
        [
            0x01, 0x01, 0x7B,
            0x20, 0x00, 0xFD, 0x11,
            0x20, 0x01, 0xFD, 0x11,
            0xFD, 0x0C, 1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 4, 0, 0, 0,
            0xFD, 0xB5, 0x01,
            0xFD, 0xAE, 0x01,
            0x22, 0x02, 0x20, 0x02,
            0xFD, 0x0D, 12, 13, 14, 15, 8, 9, 10, 11, 4, 5, 6, 7, 0, 1, 2, 3,
            0xFD, 0x1B, 0x01,
            0x0B,
        ];
        return Module(
            types: [[0x60, 0x02, 0x7F, 0x7F, 0x01, 0x7F]],
            functions: [0],
            tags: [],
            exports: ["f"],
            bodies: [body]);
    }

    // g(x) returns 2x, or throws x when it is negative and returns x + 1000 from the handler.
    // r(x) throws x, catches it as an exnref, rethrows it with throw_ref, and returns x + 7.
    private static byte[] ExceptionModule()
    {
        byte[] g =
        [
            0x00,
            0x02, 0x7F,
            0x02, 0x7F,
            0x1F, 0x7F, 0x01, 0x00, 0x00, 0x00,
            0x20, 0x00, 0x41, 0x00, 0x48, 0x04, 0x40, 0x20, 0x00, 0x08, 0x00, 0x0B,
            0x20, 0x00, 0x41, 0x02, 0x6C,
            0x0B,
            0x0C, 0x01,
            0x0B,
            0x41, 0xE8, 0x07, 0x6A,
            0x0B,
            0x0B,
        ];
        byte[] r =
        [
            0x00,
            0x02, 0x7F,
            0x02, 0x7F,
            0x1F, 0x7F, 0x01, 0x00, 0x00, 0x00,
            0x02, 0x69,
            0x1F, 0x40, 0x01, 0x03, 0x00,
            0x20, 0x00, 0x08, 0x00,
            0x0B,
            0x00,
            0x0B,
            0x0A,
            0x0B,
            0x0C, 0x01,
            0x0B,
            0x41, 0x07, 0x6A,
            0x0B,
            0x0B,
        ];
        return Module(
            types: [[0x60, 0x01, 0x7F, 0x01, 0x7F], [0x60, 0x01, 0x7F, 0x00]],
            functions: [0, 0],
            tags: [1],
            exports: ["g", "r"],
            bodies: [g, r]);
    }

    private static byte[] Module(byte[][] types, byte[] functions, byte[] tags, string[] exports, byte[][] bodies)
    {
        var module = new List<byte> { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00 };
        Section(module, 1, [(byte)types.Length, .. types.SelectMany(type => type)]);
        Section(module, 3, [(byte)functions.Length, .. functions]);
        if (tags.Length > 0)
            Section(module, 13, [(byte)tags.Length, .. tags.SelectMany(type => new byte[] { 0x00, type })]);
        Section(module, 7, [(byte)exports.Length, .. exports.SelectMany((name, index) =>
            (byte[])[(byte)name.Length, .. System.Text.Encoding.ASCII.GetBytes(name), 0x00, (byte)index])]);
        Section(module, 10, [(byte)bodies.Length, .. bodies.SelectMany(body => (byte[])[(byte)body.Length, .. body])]);
        return [.. module];
    }

    private static void Section(List<byte> module, byte id, byte[] payload)
    {
        Assert.True(payload.Length < 128);
        module.Add(id);
        module.Add((byte)payload.Length);
        module.AddRange(payload);
    }

    private static void Verify(byte[] module, WasmFeatureLoweringOptions options)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, module);
            WasmFeatureLowering.Verify(path, options);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string Run(string node, byte[] module, string export, int[][] calls)
    {
        var script = $$"""
            const { instance } = await WebAssembly.instantiate(Buffer.from("{{Convert.ToBase64String(module)}}", "base64"));
            let output = "";
            for (const args of {{System.Text.Json.JsonSerializer.Serialize(calls)}}) output += instance.exports.{{export}}(...args) + ",";
            console.log(output);
            """;
        var start = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    private static string? FindOnPath(string name)
    {
        var names = OperatingSystem.IsWindows() ? new[] { name + ".exe", name + ".cmd" } : [name];
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(directory => names.Select(file => Path.Combine(directory, file)))
            .FirstOrDefault(File.Exists);
    }
}
