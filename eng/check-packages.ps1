<#
.SYNOPSIS
Checks packages before they're published, because a published version can't be changed or deleted.

.PARAMETER Folder
Where the packages are.
#>
param([Parameter(Mandatory)][string]$Folder)

$ErrorActionPreference = 'Stop'
$names = @('', '.Hosting', '.Tasks', '.Tasks.Geo', '.Tasks.Mail', '.Tasks.MongoDb', '.Tasks.Pdf', '.Tasks.Sftp') | ForEach-Object { "UltimateTaskEngine$_" }
$problems = @()
$found = @{}
foreach ($file in Get-ChildItem $Folder -Filter *.nupkg) {
    $zip = [IO.Compression.ZipFile]::OpenRead($file.FullName)
    try {
        $entry = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' } | Select-Object -First 1
        $reader = [IO.StreamReader]::new($entry.Open())
        $metadata = ([xml]$reader.ReadToEnd()).package.metadata
        $reader.Dispose()
        $files = $zip.Entries.FullName
    }
    finally { $zip.Dispose() }

    $found[$metadata.id] = $metadata.version
    foreach ($needed in 'README.md', 'NOTICE', "lib/net10.0/$($metadata.id).dll", "lib/net10.0/$($metadata.id).xml") {
        if ($files -notcontains $needed) { $problems += "$($metadata.id) has no $needed." }
    }
    if (-not (Test-Path ($file.FullName -replace '\.nupkg$', '.snupkg'))) { $problems += "$($metadata.id) has no symbols." }
    if ($metadata.repository.url -notlike 'https://github.com/*' -or -not $metadata.repository.commit) {
        $problems += "$($metadata.id) doesn't say which public commit it was made from."
    }
    foreach ($dependency in $metadata.dependencies.group.dependency | Where-Object { $_.id -like 'UltimateTaskEngine*' }) {
        if ($dependency.version -ne "[$($metadata.version)]") { $problems += "$($metadata.id) takes other versions of $($dependency.id): $($dependency.version)." }
    }
}

$problems += $names | Where-Object { -not $found.ContainsKey($_) } | ForEach-Object { "$_ is missing." }
$problems += $found.Keys | Where-Object { $_ -notin $names } | ForEach-Object { "$_ isn't one of the packages to publish." }
if (@($found.Values | Sort-Object -Unique).Count -gt 1) { $problems += 'The packages have different versions.' }
if ($problems) { $problems | ForEach-Object { Write-Host "- $_" }; throw 'The packages are not ready.' }
Write-Host "$($found.Count) packages are ready, version $($found.Values | Select-Object -First 1)."
