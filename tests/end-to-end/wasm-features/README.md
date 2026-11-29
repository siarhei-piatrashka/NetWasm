# Engine feature matrix

`WasmFeatures` is a small program whose default build uses WebAssembly SIMD
(`Vector128` arithmetic, shuffles, widening, reductions and a lane mask) and
exception handling in the exnref encoding (an exception thrown and caught, a
`when` filter, nested `finally` on the normal and thrown paths, and a
rethrow). Every value derives from `args.Length`, and each helper is
`NoInlining`, so the optimizer cannot fold the code away. The program prints
each result and `done`, and exits with the number of failed checks.

`run-feature-matrix.ps1` builds it four times, with `NetWasmNoSimd` and
`NetWasmLegacyEh` each `false` and `true`, and decodes the component
(`WasmFeatures.wasm`) and its core module (`WasmFeatures-component.core.wasm`)
with `wasm-tools print`:

| `NetWasmNoSimd` | `NetWasmLegacyEh` | SIMD instructions | Exception handling |
| --- | --- | --- | --- |
| `false` | `false` | present | `try_table`, `throw_ref` only |
| `true` | `false` | none | `try_table`, `throw_ref` only |
| `false` | `true` | present | `try`, `catch`, `catch_all`, `rethrow` only |
| `true` | `true` | none | `try`, `catch`, `catch_all`, `rethrow` only |

Each module must also pass `wasm-tools validate --features all`. The script then
runs two builds:

1. `true`/`true` on Node.js 26.7.0, the `node.exe` NetWasm's host tools ship
   (`netwasm.hosttools.win-x64` 0.15.2, `tools/bin/node.exe`), with
   `--no-enable-sse4-1 --no-enable-sse4-2 --no-enable-avx --no-enable-avx2
   --no-experimental-wasm-exnref`. V8 supports Wasm SIMD only with SSE4.1, so
   these flags leave legacy exception handling as the only one of the three
   features. The script checks that each restriction holds: on the same
   runtime the `false`/`true` build fails with `Wasm SIMD unsupported`, the
   `true`/`false` build fails on opcode `0x1f` (`try_table`, needs
   `--experimental-wasm-exnref`), and the default build fails too.
2. `false`/`false` on Wasmtime 50.0.1 with
   `wasmtime run -W simd=y,exceptions=y WasmFeatures.wasm`. Wasmtime supports
   SIMD and exnref exception handling, but not the legacy encoding.

Both runs must exit with 0 and print the same output, ending in `done`.
A runtime that is not available is reported as `UNVERIFIED`, and binary
inspection does not stand in for it.

## Running it

The script needs PowerShell 7, the .NET 10 SDK, `wasm-tools` (tested with
1.263.0) on `PATH`, and the NetWasm packages under test. It stages each
configuration under `artifacts/wasm-features/<name>` with a `global.json` that
selects `NetWasm.Sdk`, so the repository's own settings do not apply:

```powershell
pwsh tests/end-to-end/wasm-features/run-feature-matrix.ps1 `
  -SdkVersion 0.15.2 `
  -PackagesDirectory <NuGet packages folder holding the NetWasm packages under test> `
  -NodePath "$env:USERPROFILE\.nuget\packages\netwasm.hosttools.win-x64\0.15.2\tools\bin\node.exe"
```

`-PackagesDirectory` is optional and becomes `NUGET_PACKAGES` for the builds.
`-WasmtimePath` defaults to `wasmtime` on `PATH`. `-SkipBuild` inspects and
runs earlier builds again.

To run a build by hand, from its `publish` directory:

```powershell
node --no-enable-sse4-1 --no-enable-sse4-2 --no-enable-avx --no-enable-avx2 --no-experimental-wasm-exnref netwasm.host.mjs
wasmtime run -W simd=y,exceptions=y WasmFeatures.wasm
```

## Results

On Windows x64 with NetWasm 0.15.2 plus this change, every check passed. The
SIMD counts were 547 with SIMD and 0 without, and the exception-handling counts
were 28 `try_table`/`throw_ref` or 56 legacy instructions. Both runs printed:

```text
int32x4 products: <33, -21, 105, -153> sum=-36
float32x4 scaled: <7.75, 5.875, 10.25, 6.5> max=6.5
byte checksum: 5720
lane mask: 10
normal path: 10
thrown path: caught DivideByZeroException
filtered: caught seed3
finally: 26 7
rethrown: inner 3
done
```

With both properties unset, every published `.wasm`, `.js` and `.mjs` file was
byte for byte the same as the one the unchanged 0.15.2 packages publish.
