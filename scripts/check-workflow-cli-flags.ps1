#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Fails when a workflow invokes a CLI with a flag that CLI does not accept.

.DESCRIPTION
    A workflow's `run:` blocks are opaque to YAML validation and to actionlint, so a
    mistyped flag is only discovered when the step finally executes. That is how
    `gh release create --generate-release-notes` reached the tag pipeline: the flag
    does not exist (it is `--generate-notes`), and the typo sat unexercised for
    several rounds because every earlier run died upstream of the publish step.

    This checks the flags used against a table of the flags each command actually
    accepts. The table is deliberately small and explicit: it covers the commands
    this repository invokes, and adding a command means adding its flags, which is
    the point — the list is a review artefact, not a mirror of any CLI's --help.

    Only long-form flags (`--flag`) are checked. Short flags and positional
    arguments are left alone, because they are too easy to confuse with values.
#>
[CmdletBinding()]
param(
    [string] $WorkflowDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repo = Split-Path -Parent $PSScriptRoot
if (-not $WorkflowDirectory) {
    $WorkflowDirectory = Join-Path (Join-Path $repo '.github') 'workflows'
}

# Long-form flags accepted by each command this repository invokes.
# Keep in sync with the CLI versions pinned in the workflows.
$knownFlags = @{
    'gh release create' = @(
        '--discussion-category', '--draft', '--fail-on-no-commits', '--generate-notes',
        '--latest', '--notes', '--notes-file', '--notes-from-tag', '--notes-start-tag',
        '--prerelease', '--target', '--title', '--verify-tag', '--repo'
    )
    'gh release upload' = @('--clobber', '--repo')
    'gh release view' = @('--json', '--jq', '--template', '--repo')
    'gh release delete' = @('--cleanup-tag', '--yes', '--repo')
}

if (-not (Test-Path $WorkflowDirectory)) {
    Write-Error "workflow directory not found: $WorkflowDirectory"
    exit 1
}

$failures = [System.Collections.Generic.List[string]]::new()
$checked = 0

foreach ($file in Get-ChildItem -Path $WorkflowDirectory -Filter '*.yml' -File) {
    $lines = Get-Content -LiteralPath $file.FullName

    # Collect each `run:` block as a unit. The release workflow builds an argument array,
    # so the flags sit above the command that consumes them — checking a block rather than
    # a line is what makes that shape visible.
    $blockStart = -1
    $blockIndent = 0
    $blocks = [System.Collections.Generic.List[object]]::new()

    for ($i = 0; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]

        if ($blockStart -lt 0) {
            if ($line -match '^(\s*)run:\s*[|>]') {
                $blockStart = $i + 1
                $blockIndent = $Matches[1].Length
            }
            elseif ($line -match '^(\s*run:\s+)(\S)') {
                # Single-line form: the command is on the `run:` line itself. Record where
                # it starts so the `run:` key can be blanked out without shifting columns.
                $blocks.Add([pscustomobject]@{ Start = $i; End = $i; Skip = $Matches[1].Length })
            }
            continue
        }

        $isBlank = $line -match '^\s*$'
        $indent = if ($isBlank) { $blockIndent + 1 } else { $line.Length - $line.TrimStart().Length }
        if (-not $isBlank -and $indent -le $blockIndent) {
            $blocks.Add([pscustomobject]@{ Start = $blockStart; End = $i - 1 })
            $blockStart = -1
            $i--   # re-examine this line as a possible new block
        }
    }
    if ($blockStart -ge 0) { $blocks.Add([pscustomobject]@{ Start = $blockStart; End = $lines.Count - 1 }) }

    foreach ($block in $blocks) {
        $text = ($lines[$block.Start..$block.End]) -join "`n"
        if ($block.PSObject.Properties['Skip']) {
            $text = (' ' * $block.Skip) + $text.Substring($block.Skip)
        }

        foreach ($commandMatch in [regex]::Matches($text, '(?m)^\s*(gh\s+release\s+\w+)')) {
            $command = ($commandMatch.Groups[1].Value -split '\s+') -join ' '
            if (-not $knownFlags.ContainsKey($command)) { continue }

            foreach ($flagMatch in [regex]::Matches($text, '(?<![\w-])(--[a-z][a-z0-9-]*)')) {
                $flag = $flagMatch.Groups[1].Value
                $checked++
                if ($knownFlags[$command] -notcontains $flag) {
                    $lineNumber = $block.Start + ($text.Substring(0, $flagMatch.Index) -split "`n").Count
                    $failures.Add("$($file.Name):$lineNumber`: '$command' does not accept '$flag'")
                }
            }
        }
    }
}

if ($failures.Count -gt 0) {
    Write-Host "Workflow CLI flags that the target command does not accept:" -ForegroundColor Red
    foreach ($failure in $failures) { Write-Host "  $failure" -ForegroundColor Red }
    Write-Host ''
    Write-Host "Check the flag against the CLI's own --help before changing the table in this script."
    exit 1
}

Write-Host "Workflow CLI flags are valid ($checked checked)."
exit 0
