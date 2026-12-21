# Compiles all 9 PyroWave LogQuant + Compact1 GLSL compute shaders into
# codec\overlay\shaders\logquant_compact1\*_spv.hpp using scripts\compile-codec-spv.ps1 (NDK glslc.exe).
#
# Stages codec\vendor + codec\patches\series (including bitstream\logquant-compact1.patch) in a
# temporary directory to regenerate the precompiled SPIR-V headers under codec\overlay\shaders\logquant_compact1\.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
$vendorDir = Join-Path $repo 'codec\vendor'
$patchDir = Join-Path $repo 'codec\patches'
$seriesFile = Join-Path $patchDir 'series'
$b2Patch = Join-Path $patchDir 'bitstream\logquant-compact1.patch'
$compiler = Join-Path $repo 'scripts\compile-codec-spv.ps1'
$outDir = Join-Path $repo 'codec\overlay\shaders\logquant_compact1'

if (-not (Test-Path $b2Patch)) {
    throw "Missing LogQuant + Compact1 patch: $b2Patch"
}

$tmpStage = Join-Path $env:TEMP ("pyrowave-b2-spv-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpStage | Out-Null

try {
    Copy-Item (Join-Path $vendorDir '*') $tmpStage -Recurse -Force
    & git -C $tmpStage init -q

    # Normalize CRLF -> LF on staged text files (matches scripts\build-codec.ps1).
    Get-ChildItem $tmpStage -Recurse -File | ForEach-Object {
        $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
        if ([Array]::IndexOf($bytes, [byte]0) -ge 0) { return }
        $text = [System.Text.Encoding]::UTF8.GetString($bytes)
        if ($text.Contains("`r`n")) {
            [System.IO.File]::WriteAllText($_.FullName, ($text -replace "`r`n", "`n"),
                (New-Object System.Text.UTF8Encoding $false))
        }
    }

    $entries = @(Get-Content $seriesFile | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
    if ($entries -notcontains 'bitstream/logquant-compact1.patch') {
        $entries += 'bitstream/logquant-compact1.patch'
    }
    foreach ($rel in $entries) {
        $pp = Join-Path $patchDir ($rel -replace '/', '\')
        Write-Host "Staging patch $rel"
        & git -C $tmpStage apply --unsafe-paths --whitespace=nowarn $pp
        if ($LASTEXITCODE -ne 0) { throw "Failed to apply $rel during LogQuant + Compact1 shader staging" }
    }

    $shadersDir = Join-Path $tmpStage 'shaders'
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null

    $jobs = @(
        @{ Shader = 'wavelet_quant.comp';      Out = 'wavelet_quant_v2_fp16_spv.hpp';     Sym = 'kWaveletQuantV2Fp16Spv';     Defs = @('USE_FP16_RDO=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'analyze_rate_control.comp'; Out = 'analyze_rate_control_v2_spv.hpp'; Sym = 'kAnalyzeRateControlV2Spv';   Defs = @('LOGQUANT_COMPACT1=1') },
        @{ Shader = 'block_packing_v2.comp';   Out = 'block_packing_v2_spv.hpp';          Sym = 'kBlockPackingV2Spv';         Defs = @('LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp'; Out = 'wavelet_dequant_v2_m0_spv.hpp';     Sym = 'kWaveletDequantV2M0Spv';     Defs = @('STORAGE_MODE=0', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp'; Out = 'wavelet_dequant_v2_m1_spv.hpp';     Sym = 'kWaveletDequantV2M1Spv';     Defs = @('STORAGE_MODE=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp'; Out = 'wavelet_dequant_v2_m2_spv.hpp';     Sym = 'kWaveletDequantV2M2Spv';     Defs = @('STORAGE_MODE=2', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp'; Out = 'wavelet_dequant_packed_v2_m0_spv.hpp'; Sym = 'kWaveletDequantPackedV2M0Spv'; Defs = @('STORAGE_MODE=0', 'BAND_PACKED=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp'; Out = 'wavelet_dequant_packed_v2_m1_spv.hpp'; Sym = 'kWaveletDequantPackedV2M1Spv'; Defs = @('STORAGE_MODE=1', 'BAND_PACKED=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp'; Out = 'wavelet_dequant_packed_v2_m2_spv.hpp'; Sym = 'kWaveletDequantPackedV2M2Spv'; Defs = @('STORAGE_MODE=2', 'BAND_PACKED=1', 'LOGQUANT_COMPACT1=1') }
    )

    foreach ($j in $jobs) {
        & $compiler `
            -ShaderPath (Join-Path $shadersDir $j.Shader) `
            -OutputHeader (Join-Path $outDir $j.Out) `
            -Namespace 'PyroWave::LogQuantCompact1Shaders' `
            -SymbolName $j.Sym `
            -Defines $j.Defs
        if ($LASTEXITCODE -ne 0) { throw "compile-codec-spv.ps1 failed for $($j.Out)" }
    }

    Write-Host "`nAll 9 LogQuant + Compact1 SPIR-V headers generated under codec\overlay\shaders\logquant_compact1\."
    Write-Host "Next steps:"
    Write-Host "  1. Run .\scripts\check-vendor-integrity.ps1 to verify the codec patch series."
    Write-Host "  2. Run .\scripts\build-dist.bat (ensure-codec.ps1 will rebuild both PC and Android codecs)."
} finally {
    Remove-Item $tmpStage -Recurse -Force -ErrorAction SilentlyContinue
}
