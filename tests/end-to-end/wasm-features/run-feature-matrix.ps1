# Copyright (c) 2026 Zion Sati and NetWasm contributors (https://github.com/zion-sati/NetWasm).
# SPDX-License-Identifier: LicenseRef-NetWasm-Community-1.0

# Builds WasmFeatures.csproj with every combination of NetWasmNoSimd and NetWasmLegacyEh, decodes each
# emitted core module with wasm-tools, asserts which SIMD and exception-handling instructions it holds, and
# runs the no-SIMD legacy build and the default build on runtimes restricted to the features each may use.
# See README.md for the runtimes and flags.
[CmdletBinding()]
param(
    # The NetWasm.Sdk version to build with; its packages must be restorable.
    [string]$SdkVersion = '0.15.2',
    # An optional NuGet global packages folder, such as one holding locally built NetWasm packages.
    [string]$PackagesDirectory = '',
    [string]$ArtifactsDirectory = (Join-Path $PSScriptRoot '../../../artifacts/wasm-features'),
    # Node.js for the legacy run; NetWasm's host tools ship one. Empty skips that run as unverified.
    [string]$NodePath = '',
    # Wasmtime for the default run. Empty finds it on PATH; if absent, that run is unverified.
    [string]$WasmtimePath = '',
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$failures = [System.Collections.Generic.List[string]]::new()
$unverified = [System.Collections.Generic.List[string]]::new()
function Assert-That([bool]$condition, [string]$message) {
    if ($condition) { Write-Host "  PASS $message" } else { Write-Host "  FAIL $message"; $failures.Add($message) }
}

$wasmTools = (Get-Command wasm-tools -ErrorAction Stop).Source
$configurations = @(
    @{ Name = 'default'; NoSimd = $false; LegacyEh = $false },
    @{ Name = 'nosimd'; NoSimd = $true; LegacyEh = $false },
    @{ Name = 'legacyeh'; NoSimd = $false; LegacyEh = $true },
    @{ Name = 'nosimd-legacyeh'; NoSimd = $true; LegacyEh = $true }
)

# Instructions are the first token on a line of wasm-tools' text output.
$simdPattern = '^\s*(v128\.|i8x16\.|i16x8\.|i32x4\.|i64x2\.|f32x4\.|f64x2\.)'
$modernPattern = '^\s*(try_table|throw_ref)\b'
$legacyPattern = '^\s*(try|catch|catch_all|rethrow|delegate)\b'

function Get-Instructions([string]$module) {
    $text = & $wasmTools print $module
    if ($LASTEXITCODE -ne 0) { throw "wasm-tools could not decode $module" }
    [pscustomobject]@{
        Simd = @($text | Select-String -Pattern $simdPattern).Count
        Modern = @($text | Select-String -Pattern $modernPattern).Count
        Legacy = @($text | Select-String -Pattern $legacyPattern).Count
    }
}

New-Item -ItemType Directory -Force $ArtifactsDirectory | Out-Null
foreach ($configuration in $configurations) {
    $directory = Join-Path $ArtifactsDirectory $configuration.Name
    $publish = Join-Path $directory 'publish'
    if (-not $SkipBuild) {
        Remove-Item -Recurse -Force $directory -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force $directory | Out-Null
        Copy-Item (Join-Path $PSScriptRoot 'WasmFeatures.csproj'), (Join-Path $PSScriptRoot 'Program.cs') $directory
        # A staged copy, so its global.json can select the SDK under test.
        Set-Content (Join-Path $directory 'global.json') "{ `"msbuild-sdks`": { `"NetWasm.Sdk`": `"$SdkVersion`" } }"
        # Keeps the repository's own build settings out, as for a project of its own.
        foreach ($stub in 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props') {
            Set-Content (Join-Path $directory $stub) '<Project />'
        }
        Write-Host "Building $($configuration.Name)"
        $previous = $env:NUGET_PACKAGES
        if ($PackagesDirectory) { $env:NUGET_PACKAGES = $PackagesDirectory }
        try {
            & dotnet publish (Join-Path $directory 'WasmFeatures.csproj') -c Release -o $publish -nologo -v q `
                "-p:NetWasmNoSimd=$($configuration.NoSimd.ToString().ToLowerInvariant())" `
                "-p:NetWasmLegacyEh=$($configuration.LegacyEh.ToString().ToLowerInvariant())" |
                Out-File (Join-Path $directory 'build.log')
            if ($LASTEXITCODE -ne 0) { throw "The $($configuration.Name) build failed; see $directory\build.log." }
        }
        finally {
            $env:NUGET_PACKAGES = $previous
        }
    }

    Write-Host "Inspecting $($configuration.Name)"
    # WasmFeatures.wasm is the component Wasmtime runs; WasmFeatures-component.core.wasm is the program's
    # core module that the Node.js host instantiates.
    foreach ($file in 'WasmFeatures.wasm', 'WasmFeatures-component.core.wasm') {
        $counts = Get-Instructions (Join-Path $publish $file)
        $label = "$($configuration.Name) $file"
        if ($configuration.NoSimd) {
            Assert-That ($counts.Simd -eq 0) "$label has no SIMD instructions ($($counts.Simd))"
        }
        else {
            Assert-That ($counts.Simd -gt 0) "$label has SIMD instructions ($($counts.Simd))"
        }
        if ($configuration.LegacyEh) {
            Assert-That ($counts.Modern -eq 0 -and $counts.Legacy -gt 0) `
                "$label has legacy exception handling only (legacy $($counts.Legacy), modern $($counts.Modern))"
        }
        else {
            Assert-That ($counts.Modern -gt 0 -and $counts.Legacy -eq 0) `
                "$label has modern exception handling only (modern $($counts.Modern), legacy $($counts.Legacy))"
        }
        & $wasmTools validate --features all (Join-Path $publish $file)
        Assert-That ($LASTEXITCODE -eq 0) "$label validates"
    }
}

# Runs on a runtime that lacks SIMD and modern exception handling: V8's Wasm SIMD needs SSE4.1, and
# exnref (try_table, throw_ref) is a separate flag, while legacy exception handling stays enabled.
$outputs = @{}
if ($NodePath -and (Test-Path $NodePath)) {
    $publish = Join-Path $ArtifactsDirectory 'nosimd-legacyeh\publish'
    $flags = '--no-enable-sse4-1', '--no-enable-sse4-2', '--no-enable-avx', '--no-enable-avx2',
        '--no-experimental-wasm-exnref'
    Write-Host "Running nosimd-legacyeh: $NodePath $($flags -join ' ') netwasm.host.mjs"
    $restricted = & $NodePath @flags (Join-Path $publish 'netwasm.host.mjs')
    $exit = $LASTEXITCODE
    Assert-That ($exit -eq 0) "nosimd-legacyeh exits successfully on the restricted runtime ($exit)"
    $outputs['nosimd-legacyeh'] = ($restricted -join "`n")
    # Each restriction must be real: a build that keeps either feature has to fail there, for that feature.
    foreach ($rejected in @(
            @{ Name = 'legacyeh'; Feature = 'SIMD'; Pattern = 'SIMD unsupported' },
            @{ Name = 'nosimd'; Feature = 'modern exception handling'; Pattern = 'exnref' },
            @{ Name = 'default'; Feature = 'SIMD or modern exception handling'; Pattern = 'SIMD unsupported|exnref' })) {
        $script = Join-Path $ArtifactsDirectory "$($rejected.Name)\publish\netwasm.host.mjs"
        $message = (& $NodePath @flags $script 2>&1) -join "`n"
        Assert-That (($LASTEXITCODE -ne 0) -and ($message -match $rejected.Pattern)) `
            "the $($rejected.Name) build is rejected by the restricted runtime for $($rejected.Feature)"
    }
}
else {
    $unverified.Add('nosimd-legacyeh on a runtime without SIMD or modern exception handling (no -NodePath)')
}

if (-not $WasmtimePath) { $WasmtimePath = (Get-Command wasmtime -ErrorAction SilentlyContinue)?.Source }
if ($WasmtimePath) {
    $component = Join-Path $ArtifactsDirectory 'default\publish\WasmFeatures.wasm'
    Write-Host "Running default: $WasmtimePath run -W simd=y,exceptions=y $component"
    $full = & $WasmtimePath run -W simd=y,exceptions=y $component
    $exit = $LASTEXITCODE
    Assert-That ($exit -eq 0) "default exits successfully on Wasmtime ($exit)"
    $outputs['default'] = ($full -join "`n")
}
else {
    $unverified.Add('default on a runtime with SIMD and modern exception handling (no wasmtime)')
}

if ($outputs.Count -eq 2) {
    Write-Host '--- output ---'
    Write-Host $outputs['default']
    Assert-That ($outputs['default'] -ceq $outputs['nosimd-legacyeh']) 'both runs print identical output'
    Assert-That ($outputs['default'].EndsWith('done')) 'the program reports no failures'
}

foreach ($item in $unverified) { Write-Host "UNVERIFIED $item" }
if ($failures.Count -gt 0) {
    Write-Host "$($failures.Count) check(s) failed."
    exit 1
}
Write-Host ($(if ($unverified.Count -gt 0) { 'All run checks passed; some checks are unverified.' } else { 'All checks passed.' }))
