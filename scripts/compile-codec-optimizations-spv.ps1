# Compiles all precompiled SPIR-V headers for the PyrolinkVR codec optimizations:
#   1. Bitstream v1 Wave 1 + Wave 2 wavelet_quant_roi_spv / wavelet_quant_fp16_spv in codec\overlay\shaders\slangmosh.hpp
#      (compiled before conditional-replenishment.patch adds SSBO binding 4)
#   2. Bitstream v1 Conditional Replenishment header codec\overlay\shaders\wavelet_quant_cr_spv.hpp
#   3. All 9 LogQuant + Compact1 headers under codec\overlay\shaders\logquant_compact1\
#      (LogQuant compute_quant_scale 0.0625 headroom fix + alignment-safe vectorized header loads on STORAGE_MODE != 2, pure fetch_u8 on STORAGE_MODE == 2)
#   4. All 8 HAM lens-corner early-out idwt_quad_synth headers under codec\overlay\shaders\ham_idwt\
#
# Stages codec\vendor + codec\patches\series in a temporary directory and invokes scripts\compile-codec-spv.ps1.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
$vendorDir = Join-Path $repo 'codec\vendor'
$patchDir = Join-Path $repo 'codec\patches'
$seriesFile = Join-Path $patchDir 'series'
$compiler = Join-Path $repo 'scripts\compile-codec-spv.ps1'
$overlayShadersDir = Join-Path $repo 'codec\overlay\shaders'
$slangmoshPath = Join-Path $overlayShadersDir 'slangmosh.hpp'
$lqOutDir = Join-Path $overlayShadersDir 'logquant_compact1'
$hamOutDir = Join-Path $overlayShadersDir 'ham_idwt'

$tmpStage = Join-Path $env:TEMP ("pyrowave-opt-spv-" + [guid]::NewGuid().ToString('N'))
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
    $compiledV1Base = $false
    foreach ($rel in $entries) {
        if ($rel -eq 'encoder/conditional-replenishment.patch') {
            # Compile non-CR Wave 1 + Wave 2 wavelet_quant (3 SSBO bindings, matching slangmosh.hpp)
            # before conditional-replenishment.patch adds SSBO binding 4.
            $slangText = [System.IO.File]::ReadAllText($slangmoshPath)
            $v1Jobs = @(
                @{ Sym = 'wavelet_quant_roi_spv';  Defs = @('USE_FP16_RDO=0'); Indent = "`t`t" },
                @{ Sym = 'wavelet_quant_fp16_spv'; Defs = @('USE_FP16_RDO=1'); Indent = "`t`t`t" }
            )
            foreach ($vj in $v1Jobs) {
                $tmpHdr = Join-Path $tmpStage ($vj.Sym + '.hpp')
                & $compiler `
                    -ShaderPath (Join-Path $tmpStage 'shaders\wavelet_quant.comp') `
                    -OutputHeader $tmpHdr `
                    -Namespace 'PyroWave' `
                    -SymbolName $vj.Sym `
                    -Defines $vj.Defs
                if ($LASTEXITCODE -ne 0) { throw "compile-codec-spv.ps1 failed for $($vj.Sym)" }
                $hdrText = [System.IO.File]::ReadAllText($tmpHdr)
                $words = @([regex]::Matches($hdrText, '0x[0-9a-fA-F]{8}u') | ForEach-Object { $_.Value })
                if ($words.Count -lt 20) { throw "Unexpected SPIR-V word count for $($vj.Sym): $($words.Count)" }
                $bodyLines = New-Object System.Collections.Generic.List[string]
                for ($wi = 0; $wi -lt $words.Count; $wi += 12) {
                    $wend = [Math]::Min($wi + 12, $words.Count) - 1
                    $bodyLines.Add($vj.Indent + ($words[$wi..$wend] -join ', ') + ',')
                }
                $pattern = "(?s)([ \t]*static const uint32_t $([regex]::Escape($vj.Sym))\[\] = \{\r?\n).*?(\r?\n[ \t]*\};)"
                $rx = New-Object System.Text.RegularExpressions.Regex $pattern
                if (-not $rx.IsMatch($slangText)) {
                    throw "Could not find $($vj.Sym) array in $slangmoshPath"
                }
                $replacementBody = $bodyLines -join "`n"
                $slangText = $rx.Replace($slangText, [System.Text.RegularExpressions.MatchEvaluator]{
                    param($m) $m.Groups[1].Value + $replacementBody + $m.Groups[2].Value
                }, 1)
                Write-Host "Updated $($vj.Sym) in slangmosh.hpp ($($words.Count) SPIR-V words)."
            }
            [System.IO.File]::WriteAllText($slangmoshPath, $slangText, (New-Object System.Text.UTF8Encoding $false))
            $compiledV1Base = $true
        }

        $pp = Join-Path $patchDir ($rel -replace '/', '\')
        Write-Host "Staging patch $rel"
        & git -C $tmpStage apply --unsafe-paths --whitespace=nowarn $pp
        if ($LASTEXITCODE -ne 0) { throw "Failed to apply $rel during shader staging" }
    }
    if (-not $compiledV1Base) {
        throw 'encoder/conditional-replenishment.patch not found in series; skipped v1 slangmosh.hpp update'
    }

    $shadersDir = Join-Path $tmpStage 'shaders'
    New-Item -ItemType Directory -Force -Path $lqOutDir | Out-Null
    New-Item -ItemType Directory -Force -Path $hamOutDir | Out-Null

    # Bitstream v1 Conditional Replenishment wavelet_quant (Wave 1 + Wave 2 + CR binding 4, without LOGQUANT_COMPACT1)
    & $compiler `
        -ShaderPath (Join-Path $shadersDir 'wavelet_quant.comp') `
        -OutputHeader (Join-Path $overlayShadersDir 'wavelet_quant_cr_spv.hpp') `
        -Namespace 'PyroWave::ConditionalReplenishment' `
        -SymbolName 'kWaveletQuantCrFp16Spv' `
        -Defines @('USE_FP16_RDO=1')
    if ($LASTEXITCODE -ne 0) { throw 'compile-codec-spv.ps1 failed for wavelet_quant_cr_spv.hpp' }

    $lqJobs = @(
        @{ Shader = 'wavelet_quant.comp';        Out = 'wavelet_quant_v2_fp16_spv.hpp';        Sym = 'kWaveletQuantV2Fp16Spv';        Defs = @('USE_FP16_RDO=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'analyze_rate_control.comp'; Out = 'analyze_rate_control_v2_spv.hpp';      Sym = 'kAnalyzeRateControlV2Spv';      Defs = @('LOGQUANT_COMPACT1=1') },
        @{ Shader = 'block_packing_v2.comp';     Out = 'block_packing_v2_spv.hpp';             Sym = 'kBlockPackingV2Spv';            Defs = @('LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp';   Out = 'wavelet_dequant_v2_m0_spv.hpp';        Sym = 'kWaveletDequantV2M0Spv';        Defs = @('STORAGE_MODE=0', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp';   Out = 'wavelet_dequant_v2_m1_spv.hpp';        Sym = 'kWaveletDequantV2M1Spv';        Defs = @('STORAGE_MODE=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp';   Out = 'wavelet_dequant_v2_m2_spv.hpp';        Sym = 'kWaveletDequantV2M2Spv';        Defs = @('STORAGE_MODE=2', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp';   Out = 'wavelet_dequant_packed_v2_m0_spv.hpp'; Sym = 'kWaveletDequantPackedV2M0Spv'; Defs = @('STORAGE_MODE=0', 'BAND_PACKED=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp';   Out = 'wavelet_dequant_packed_v2_m1_spv.hpp'; Sym = 'kWaveletDequantPackedV2M1Spv'; Defs = @('STORAGE_MODE=1', 'BAND_PACKED=1', 'LOGQUANT_COMPACT1=1') },
        @{ Shader = 'wavelet_dequant_v2.comp';   Out = 'wavelet_dequant_packed_v2_m2_spv.hpp'; Sym = 'kWaveletDequantPackedV2M2Spv'; Defs = @('STORAGE_MODE=2', 'BAND_PACKED=1', 'LOGQUANT_COMPACT1=1') }
    )

    foreach ($j in $lqJobs) {
        & $compiler `
            -ShaderPath (Join-Path $shadersDir $j.Shader) `
            -OutputHeader (Join-Path $lqOutDir $j.Out) `
            -Namespace 'PyroWave::LogQuantCompact1Shaders' `
            -SymbolName $j.Sym `
            -Defines $j.Defs
        if ($LASTEXITCODE -ne 0) { throw "compile-codec-spv.ps1 failed for $($j.Out)" }
    }

    $hamJobs = @(
        @{ Out = 'idwt_ham_f0_p0_d0_spv.hpp'; Sym = 'kIdwtHamF0P0D0Spv'; Defs = @('FP16=0', 'PRECISION=0', 'DUAL=0') },
        @{ Out = 'idwt_ham_f0_p2_d0_spv.hpp'; Sym = 'kIdwtHamF0P2D0Spv'; Defs = @('FP16=0', 'PRECISION=2', 'DUAL=0') },
        @{ Out = 'idwt_ham_f0_p0_d1_spv.hpp'; Sym = 'kIdwtHamF0P0D1Spv'; Defs = @('FP16=0', 'PRECISION=0', 'DUAL=1') },
        @{ Out = 'idwt_ham_f0_p2_d1_spv.hpp'; Sym = 'kIdwtHamF0P2D1Spv'; Defs = @('FP16=0', 'PRECISION=2', 'DUAL=1') },
        @{ Out = 'idwt_ham_f1_p0_d0_spv.hpp'; Sym = 'kIdwtHamF1P0D0Spv'; Defs = @('FP16=1', 'PRECISION=0', 'DUAL=0') },
        @{ Out = 'idwt_ham_f1_p1_d0_spv.hpp'; Sym = 'kIdwtHamF1P1D0Spv'; Defs = @('FP16=1', 'PRECISION=1', 'DUAL=0') },
        @{ Out = 'idwt_ham_f1_p0_d1_spv.hpp'; Sym = 'kIdwtHamF1P0D1Spv'; Defs = @('FP16=1', 'PRECISION=0', 'DUAL=1') },
        @{ Out = 'idwt_ham_f1_p1_d1_spv.hpp'; Sym = 'kIdwtHamF1P1D1Spv'; Defs = @('FP16=1', 'PRECISION=1', 'DUAL=1') }
    )

    foreach ($j in $hamJobs) {
        & $compiler `
            -ShaderPath (Join-Path $shadersDir 'idwt_quad_synth.comp') `
            -OutputHeader (Join-Path $hamOutDir $j.Out) `
            -Namespace 'PyroWave::HamIdwtShaders' `
            -SymbolName $j.Sym `
            -Defines $j.Defs
        if ($LASTEXITCODE -ne 0) { throw "compile-codec-spv.ps1 failed for $($j.Out)" }
    }

    Write-Host "`nUpdated 2 v1 wavelet_quant arrays in slangmosh.hpp, wavelet_quant_cr_spv.hpp, 9 LogQuant+Compact1 headers, and 8 HAM iDWT headers cleanly."
    Write-Host "Next steps:"
    Write-Host "  1. Run .\scripts\check-vendor-integrity.ps1"
    Write-Host "  2. Run .\scripts\build-codec.ps1 and .\scripts\build-codec-android.ps1"
} finally {
    Remove-Item $tmpStage -Recurse -Force -ErrorAction SilentlyContinue
}
