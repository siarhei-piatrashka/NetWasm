// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using NetWasm.Hosting.Build.JavaScript;

namespace NetWasm.Hosting.Build.Tests;

public sealed class LegacyExceptionModuleStubsTests
{
    // (module (func (try (do) (catch_all))))
    private static readonly byte[] Module =
    [
        0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
        0x01, 0x04, 0x01, 0x60, 0x00, 0x00,
        0x03, 0x02, 0x01, 0x00,
        0x0A, 0x08, 0x01, 0x06, 0x00, 0x06, 0x40, 0x19, 0x0B, 0x0B,
    ];

    private static readonly byte[] StubbedModule =
    [
        0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00,
        0x01, 0x04, 0x01, 0x60, 0x00, 0x00,
        0x03, 0x02, 0x01, 0x00,
        0x0A, 0x05, 0x01, 0x03, 0x00, 0x00, 0x0B,
    ];

    [Fact]
    public void StubsOnlyCoreModuleCodeAndRestoresTheOriginals()
    {
        byte[] custom = [0x00, 0x02, 0x01, 0x78];
        var component = Component([.. custom, .. CoreModule(Module)]);

        var (stubbed, originals) = LegacyExceptionModuleStubs.Stub(component);

        Assert.Equal(Component([.. custom, .. CoreModule(StubbedModule)]), stubbed);
        using var directory = TemporaryDirectory.Create();
        var core = Path.Combine(directory.Path, "program-component.core.wasm");
        var other = Path.Combine(directory.Path, "other.wasm");
        File.WriteAllBytes(core, StubbedModule);
        File.WriteAllBytes(other, [1, 2, 3]);
        LegacyExceptionModuleStubs.Restore([core, other], originals);
        Assert.Equal(Module, File.ReadAllBytes(core));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(other));
    }

    [Fact]
    public void RestoreRejectsOutputWithoutEveryStub()
    {
        var (_, originals) = LegacyExceptionModuleStubs.Stub(Component(CoreModule(Module)));
        using var directory = TemporaryDirectory.Create();
        var core = Path.Combine(directory.Path, "program-component.core.wasm");
        File.WriteAllBytes(core, Module);

        Assert.Throws<InvalidOperationException>(() => LegacyExceptionModuleStubs.Restore([core], originals));
    }

    private static byte[] Component(byte[] sections) =>
        [0x00, 0x61, 0x73, 0x6D, 0x0D, 0x00, 0x01, 0x00, .. sections];

    private static byte[] CoreModule(byte[] module) => [0x01, checked((byte)module.Length), .. module];
}
