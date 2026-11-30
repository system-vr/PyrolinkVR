# Fails if an internal markdown link points at a file that does not exist.
# Docs carry the spike protocols and the plan's cross-references, so a broken
# link means a decision or a constraint lost its evidence trail.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot

$broken = @()
Get-ChildItem -Path $repo -Recurse -Filter *.md -File |
    Where-Object { $_.FullName -notmatch '\\bin\\|\\obj\\|\\thirdparty\\|\\third_party\\|\\node_modules\\|\\docs\\ignore\\|\\codec\\vendor\\|\\codec\\build\\|\\client-android\\build\\|\\dist\\' } |
    ForEach-Object {
        $file = $_
        $text = Get-Content $file.FullName -Raw
        foreach ($m in [regex]::Matches($text, '\]\((\./[^)#]+|\.\./[^)#]+)\)')) {
            $rel = $m.Groups[1].Value
            $target = Join-Path $file.DirectoryName $rel
            if (-not (Test-Path $target)) {
                $broken += "$($file.FullName): $rel"
            }
        }
    }

if ($broken.Count -gt 0) {
    $broken | ForEach-Object { Write-Host "BROKEN LINK: $_" }
    Write-Error "$($broken.Count) broken internal link(s)"
}
Write-Host 'All internal markdown links resolve.'