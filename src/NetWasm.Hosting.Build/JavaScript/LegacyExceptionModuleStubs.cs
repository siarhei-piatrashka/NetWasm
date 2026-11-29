// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

namespace NetWasm.Hosting.Build.JavaScript;

// jco validates a component's core modules without WebAssembly's legacy exception-handling feature, which
// NetWasmLegacyEh uses, but only reads their imports and exports and copies their bytes unchanged. jco
// therefore transpiles a copy whose core modules' function bodies are each just unreachable, and every module
// it writes out is then replaced by the module it stands in for.
internal static class LegacyExceptionModuleStubs
{
    private const byte CoreModuleSection = 1;
    private const byte CodeSection = 10;

    // Returns the component with its top-level core modules stubbed, and each stub's original.
    public static (byte[] Component, IReadOnlyDictionary<string, byte[]> Originals) Stub(byte[] component)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (component.Length < 8)
            throw Invalid();
        var originals = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var output = new List<byte>(component.Length);
        output.AddRange(component.AsSpan(0, 8));
        var position = 8;
        while (position < component.Length)
        {
            var id = component[position++];
            var size = checked((int)ReadUnsigned(component, ref position));
            if (size > component.Length - position)
                throw Invalid();
            var payload = component.AsSpan(position, size);
            position += size;
            if (id != CoreModuleSection)
            {
                Append(output, id, payload);
                continue;
            }
            var original = payload.ToArray();
            var stub = StubModule(original);
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stub));
            if (originals.TryGetValue(key, out var existing) && !existing.AsSpan().SequenceEqual(original))
                throw new InvalidOperationException(
                    "The NetWasm component has core modules that differ only in their code.");
            originals[key] = original;
            Append(output, id, stub);
        }
        return ([.. output], originals);
    }

    // Puts each original module back in place of its stub in jco's output.
    public static void Restore(IEnumerable<string> paths, IReadOnlyDictionary<string, byte[]> originals)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(originals);
        var restored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
            if (originals.TryGetValue(key, out var original))
            {
                File.WriteAllBytes(path, original);
                restored.Add(key);
            }
        }
        if (restored.Count != originals.Count)
            throw new InvalidOperationException(
                "The NetWasm component transpiler did not write a component core module unchanged.");
    }

    private static byte[] StubModule(byte[] module)
    {
        if (module.Length < 8)
            throw Invalid();
        var output = new List<byte>(module.Length);
        output.AddRange(module.AsSpan(0, 8));
        var position = 8;
        while (position < module.Length)
        {
            var id = module[position++];
            var size = checked((int)ReadUnsigned(module, ref position));
            if (size > module.Length - position)
                throw Invalid();
            var payload = module.AsSpan(position, size);
            position += size;
            if (id != CodeSection)
            {
                Append(output, id, payload);
                continue;
            }
            var cursor = 0;
            var bodies = payload.ToArray();
            var count = ReadUnsigned(bodies, ref cursor);
            var code = new List<byte>();
            WriteUnsigned(code, count);
            for (var index = 0UL; index < count; index++)
            {
                var length = checked((int)ReadUnsigned(bodies, ref cursor));
                if (length > bodies.Length - cursor)
                    throw Invalid();
                cursor += length;
                // No locals, unreachable, end.
                code.AddRange([3, 0, 0x00, 0x0B]);
            }
            if (cursor != bodies.Length)
                throw Invalid();
            Append(output, id, code.ToArray());
        }
        return [.. output];
    }

    private static void Append(List<byte> output, byte id, ReadOnlySpan<byte> payload)
    {
        output.Add(id);
        WriteUnsigned(output, (ulong)payload.Length);
        output.AddRange(payload);
    }

    private static ulong ReadUnsigned(byte[] bytes, ref int position)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (position >= bytes.Length)
                throw Invalid();
            var next = bytes[position++];
            value |= (ulong)(next & 0x7F) << shift;
            if ((next & 0x80) == 0)
                return value;
        }
        throw Invalid();
    }

    private static void WriteUnsigned(List<byte> output, ulong value)
    {
        do
        {
            var next = (byte)(value & 0x7F);
            value >>= 7;
            output.Add(value == 0 ? next : (byte)(next | 0x80));
        }
        while (value != 0);
    }

    private static InvalidOperationException Invalid() =>
        new("The NetWasm component is not a well-formed WebAssembly component.");
}
