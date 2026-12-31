#requires -Version 7
<#
.SYNOPSIS
  Checks the code with the rules of Rider and ReSharper. Fails (exit 1) if there's a warning.

.DESCRIPTION
  Uses JetBrains' free command-line tools, which "dotnet tool restore" gets from nuget.org. The rules that are off are in
  .editorconfig, each with the reason. Build first, or leave out -NoBuild.

.EXAMPLE
  pwsh eng/inspect.ps1
#>
param([switch]$NoBuild)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) "ute-inspect-$PID"
New-Item -ItemType Directory $work | Out-Null
Push-Location $root
try {
  dotnet tool restore | Out-Host
  if ($LASTEXITCODE -ne 0) { throw 'The tools could not be restored.' }
  if (-not $NoBuild) {
    dotnet build -v q --nologo | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }
  }

  $report = Join-Path $work 'report.sarif'
  dotnet jb inspectcode UltimateTaskEngine.slnx --no-build --severity=WARNING --format=Sarif "--output=$report" "--caches-home=$work" --verbosity=WARN | Out-Host
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path $report)) { throw 'The inspection did not finish.' }

  $found = @((Get-Content -Raw $report | ConvertFrom-Json).runs[0].results | Where-Object { $_ })
  foreach ($one in $found) {
    $place = $one.locations[0].physicalLocation
    Write-Host "$($place.artifactLocation.uri):$($place.region.startLine): $($one.ruleId): $($one.message.text)"
  }

  Write-Host "$($found.Count) warning(s)."
  if ($found.Count -gt 0) { exit 1 }
}
finally {
  Pop-Location
  Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
