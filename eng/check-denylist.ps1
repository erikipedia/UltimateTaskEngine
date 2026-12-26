#requires -Version 7
<#
.SYNOPSIS
  Fails (exit 1) if any denylisted term appears in the repository.

.DESCRIPTION
  The denylist is a plain-text file kept OUTSIDE the repo: one term per line,
  matched case-insensitively as a literal substring. Blank lines and lines
  starting with # are ignored.

  Hits are reported by file, line and term NUMBER only, never the term itself,
  so build and CI logs don't leak the banned names.

.EXAMPLE
  pwsh eng/check-denylist.ps1 -Root . -Denylist ~/.config/ultimatetaskengine/denylist.txt
#>
param(
  [Parameter(Mandatory)][string]$Root,
  [Parameter(Mandatory)][string]$Denylist
)
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $Denylist)) {
  Write-Host "Denylist check skipped: no list at $Denylist"
  exit 0
}

$terms = @(Get-Content -LiteralPath $Denylist | ForEach-Object { $_.Trim() } | Where-Object { $_ -and -not $_.StartsWith('#') })
if ($terms.Count -eq 0) { Write-Host 'Denylist is empty; nothing to check.'; exit 0 }

$skipDirs = '[\\/](\.git|bin|obj|\.vs|\.idea|node_modules|TestResults|artifacts)([\\/]|$)'
$binary   = '(?i)\.(png|jpe?g|gif|ico|bmp|dll|exe|pdb|zip|nupkg|snupkg|woff2?|ttf|eot)$'

$hits = 0
foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -File -Force) {
  $rel = [IO.Path]::GetRelativePath($Root, $file.FullName)
  if ($rel -match $skipDirs -or $file.Name -match $binary -or $file.Length -gt 8MB) { continue }

  # Also check the file's own path (folder and file names).
  for ($t = 0; $t -lt $terms.Count; $t++) {
    if ($rel.IndexOf($terms[$t], [StringComparison]::OrdinalIgnoreCase) -ge 0) {
      Write-Host "${rel}: path contains denylisted term #$($t + 1)"; $hits++
    }
  }

  $n = 0
  foreach ($line in [IO.File]::ReadLines($file.FullName)) {
    $n++
    for ($t = 0; $t -lt $terms.Count; $t++) {
      if ($line.IndexOf($terms[$t], [StringComparison]::OrdinalIgnoreCase) -ge 0) {
        Write-Host "${rel}(${n}): error UTE0001: denylisted term #$($t + 1)"; $hits++
      }
    }
  }
}

if ($hits -gt 0) {
  Write-Host "Denylist check failed: $hits hit(s). Remove the banned terms (see your local denylist for term numbers)."
  exit 1
}
Write-Host "Denylist check passed ($($terms.Count) terms)."
exit 0
