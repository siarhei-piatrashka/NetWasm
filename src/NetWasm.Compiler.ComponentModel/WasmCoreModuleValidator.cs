// Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
// SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

using System;

namespace NetWasm.Compiler.ComponentModel;

public interface IWasmCoreModuleValidator
{
    void Validate(string path, ComponentTarget target);
}

public sealed class WasmCoreModuleValidator(
    IComponentPackageOperationRunner operations) : IWasmCoreModuleValidator
{
    private readonly IComponentPackageOperationRunner _operations = operations ??
        throw new ArgumentNullException(nameof(operations));

    private const string BaseFeatures =
        "mvp,mutable-global,saturating-float-to-int,sign-extension,reference-types," +
        "multi-value,bulk-memory,exceptions,multi-memory";

    public void Validate(string path, ComponentTarget target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(target);
        if (target.Width is not ("wasm32" or "wasm64"))
        {
            throw new ArgumentOutOfRangeException(nameof(target));
        }
        // Tags belong to the exceptions feature, so legacy exception handling adds to it.
        var features = BaseFeatures +
            (target.Features.LegacyExceptionHandling ? ",legacy-exceptions" : string.Empty) +
            (target.Features.NoSimd ? string.Empty : ",simd") +
            (target.Width == "wasm64" ? ",memory64" : string.Empty);
        _operations.Run(["validate", path, "--features", features],
            "validate the linked core module");
    }
}
