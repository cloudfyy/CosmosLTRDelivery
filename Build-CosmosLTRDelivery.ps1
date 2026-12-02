#Requires -Version 7.2
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot 'dist\CosmosLTRDelivery'),

    [switch] $CreateZip,

    [switch] $Force
)

$ErrorActionPreference = 'Stop'
$automationRoot = Join-Path $PSScriptRoot 'automation'
$deliverySourceRoot = Join-Path $PSScriptRoot 'tool\source'
$ltrProject = Join-Path $deliverySourceRoot 'LTRTool\LTRTool.csproj'
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)

foreach ($required in @($ltrProject, $deliverySourceRoot, $automationRoot)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Required package source was not found: $required"
    }
}
if (Test-Path -LiteralPath $outputPath) {
    if (-not $Force) {
        throw "Output directory already exists: $outputPath. Use -Force to replace it."
    }
    Remove-Item -LiteralPath $outputPath -Recurse -Force
}
$null = New-Item -ItemType Directory -Path $outputPath -Force

function Copy-SourceTree {
    param(
        [string] $Source,
        [string] $Destination
    )
    foreach ($file in Get-ChildItem -LiteralPath $Source -Recurse -File) {
        if ($file.Extension -notin @('.cs', '.csproj') -or
            $file.FullName -match '[\\/](bin|obj)[\\/]') {
            continue
        }
        $relative = $file.FullName.Substring($Source.Length).TrimStart('\', '/')
        $target = Join-Path $Destination $relative
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
        [IO.File]::Copy($file.FullName, $target, $true)
    }
}

function Assert-SourceOnlyPackage {
    param([string] $Path)

    $violations = @(
        Get-ChildItem -LiteralPath $Path -Recurse -Force |
            ForEach-Object {
                $relative = $_.FullName.Substring($Path.Length).TrimStart('\', '/')
                $segments = @($relative -split '[\\/]')
                $isGeneratedDirectory = @($segments | Where-Object {
                    $_ -in @('bin', 'obj')
                }).Count -gt 0
                $isGeneratedFile = -not $_.PSIsContainer -and
                    $_.Name -match '\.(dll|exe|pdb|lib|so|dylib|nupkg|snupkg|deps\.json|runtimeconfig\.json)$'
                if ($isGeneratedDirectory -or $isGeneratedFile) {
                    $relative
                }
            }
    )
    if ($violations.Count -gt 0) {
        throw "Source-only package validation failed. Generated artifacts were found:`n  $($violations -join "`n  ")"
    }
}

function Remove-GeneratedPackageArtifacts {
    param([string] $Path)

    $generatedDirectories = @(
        Get-ChildItem -LiteralPath $Path -Directory -Recurse -Force |
            Where-Object { $_.Name -in @('bin', 'obj') } |
            Sort-Object { $_.FullName.Length } -Descending
    )
    foreach ($directory in $generatedDirectories) {
        if (Test-Path -LiteralPath $directory.FullName) {
            Remove-Item -LiteralPath $directory.FullName -Recurse -Force
        }
    }
    Get-ChildItem -LiteralPath $Path -File -Recurse -Force |
        Where-Object {
            $_.Name -match '\.(dll|exe|pdb|lib|so|dylib|nupkg|snupkg|deps\.json|runtimeconfig\.json)$'
        } |
        Remove-Item -Force
}

function Assert-SourceOnlyZip {
    param([string] $Path)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $violations = @(
            $archive.Entries |
                Where-Object {
                    $segments = @($_.FullName -split '[\\/]')
                    ($segments | Where-Object { $_ -in @('bin', 'obj') }).Count -gt 0 -or
                        $_.Name -match '\.(dll|exe|pdb|lib|so|dylib|nupkg|snupkg|deps\.json|runtimeconfig\.json)$'
                } |
                ForEach-Object { $_.FullName }
        )
        if ($violations.Count -gt 0) {
            throw "ZIP source-only validation failed. Generated artifacts were found:`n  $($violations -join "`n  ")"
        }
    }
    finally {
        $archive.Dispose()
    }
}

function Copy-SourceOnlyPackage {
    param(
        [string] $Source,
        [string] $Destination
    )

    foreach ($file in Get-ChildItem -LiteralPath $Source -File -Recurse -Force) {
        $relative = $file.FullName.Substring($Source.Length).TrimStart('\', '/')
        $segments = @($relative -split '[\\/]')
        if (($segments | Where-Object { $_ -in @('bin', 'obj') }).Count -gt 0 -or
            $file.Name -match '\.(dll|exe|pdb|lib|so|dylib|nupkg|snupkg|deps\.json|runtimeconfig\.json)$') {
            continue
        }
        $target = Join-Path $Destination $relative
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
        [IO.File]::Copy($file.FullName, $target, $true)
    }
}

$sourceRoot = Join-Path $outputPath 'tool\source'
Copy-SourceTree -Source $deliverySourceRoot -Destination $sourceRoot
Copy-Item -LiteralPath (Join-Path $deliverySourceRoot 'global.json') `
    -Destination (Join-Path $sourceRoot 'global.json') -Force
Copy-Item -LiteralPath (Join-Path $deliverySourceRoot 'NuGet.Config') `
    -Destination (Join-Path $sourceRoot 'NuGet.Config') -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Build-LTRTool.ps1') `
    -Destination (Join-Path $outputPath 'Build-LTRTool.ps1') -Force

$automationOutput = Join-Path $outputPath 'automation'
foreach ($relative in @(
    'Export-CosmosLTR.ps1'
    'Publish-CosmosRunbooks.ps1'
    'Start-CosmosBackup.ps1'
    'CosmosRunbookPublishing.psm1'
    'CosmosAutomationJobs.psm1'
    'CosmosLtrRunbook\CosmosLtrRunbook.psm1'
)) {
    $source = Join-Path $automationRoot $relative
    $target = Join-Path $automationOutput $relative
    $null = New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force
    Copy-Item -LiteralPath $source -Destination $target -Force
}
foreach ($relative in @(
    'config.nosql.example.json'
    'config.gremlin.example.json'
)) {
    $target = Join-Path $outputPath 'config'
    $null = New-Item -ItemType Directory -Path $target -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "config\$relative") `
        -Destination (Join-Path $target $relative) -Force
}
foreach ($item in @(
    @{
        Source = 'rbac\Grant-CosmosLTRPermissions.ps1'
        Destination = 'rbac'
    },
    @{
        Source = 'worker\Install-CosmosLTRTool.sh'
        Destination = 'worker'
    }
)) {
    $target = Join-Path $outputPath $item.Destination
    $null = New-Item -ItemType Directory -Path $target -Force
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $item.Source) `
        -Destination (Join-Path $target (Split-Path -Leaf $item.Source)) -Force
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') `
    -Destination (Join-Path $outputPath 'README.md') -Force

Remove-GeneratedPackageArtifacts -Path $outputPath
Assert-SourceOnlyPackage -Path $outputPath

$manifest = [ordered]@{
    schemaVersion = 1
    package = 'CosmosLTRDelivery'
    builtAtUtc = (Get-Date).ToUniversalTime().ToString('o')
    ltrTargetFramework = 'net10.0'
    automationRuntime = 'PowerShell72'
    project = 'tool\source\LTRTool\LTRTool.csproj'
    testsProject = 'tool\source\LTRTool.Tests\LTRTool.Tests.csproj'
    runbook = 'automation\Export-CosmosLTR.ps1'
    binariesIncluded = $false
}
$manifest | ConvertTo-Json -Depth 5 |
    Set-Content -LiteralPath (Join-Path $outputPath 'package.json') -Encoding utf8

$checksumPath = Join-Path $outputPath 'SHA256SUMS.txt'
$checksumLines = foreach ($file in Get-ChildItem -LiteralPath $outputPath -Recurse -File |
    Where-Object { $_.FullName -ne $checksumPath } |
    Sort-Object FullName) {
    $relative = $file.FullName.Substring($outputPath.Length).TrimStart('\', '/').Replace('\', '/')
    '{0}  {1}' -f (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $relative
}
[IO.File]::WriteAllLines(
    $checksumPath,
    $checksumLines,
    [Text.UTF8Encoding]::new($false))

Remove-GeneratedPackageArtifacts -Path $outputPath
Assert-SourceOnlyPackage -Path $outputPath

$result = [pscustomobject]@{
    OutputDirectory = $outputPath
    FileCount = @(Get-ChildItem -LiteralPath $outputPath -Recurse -File).Count
    ZipPath = $null
    ZipSha256 = $null
    ZipSha256Path = $null
}
if ($CreateZip) {
    $zipPath = "$outputPath.zip"
    if (Test-Path -LiteralPath $zipPath) {
        if (-not $Force) {
            throw "ZIP already exists: $zipPath. Use -Force to replace it."
        }
        Remove-Item -LiteralPath $zipPath -Force
    }
    $zipSha256Path = "$zipPath.sha256"
    if (Test-Path -LiteralPath $zipSha256Path) {
        Remove-Item -LiteralPath $zipSha256Path -Force
    }
    $archiveSource = Join-Path ([IO.Path]::GetTempPath()) (
        'cosmos-ltr-archive-' + [guid]::NewGuid().ToString('N')
    )
    try {
        Copy-SourceOnlyPackage -Source $outputPath -Destination $archiveSource
        Assert-SourceOnlyPackage -Path $archiveSource
        Compress-Archive -Path (Join-Path $archiveSource '*') `
            -DestinationPath $zipPath -Force
        Assert-SourceOnlyZip -Path $zipPath
    }
    finally {
        Remove-Item -LiteralPath $archiveSource -Recurse -Force `
            -ErrorAction SilentlyContinue
    }
    $zipSha256 = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText(
        $zipSha256Path,
        "$zipSha256  $([IO.Path]::GetFileName($zipPath))`n",
        [Text.UTF8Encoding]::new($false))
    $result.ZipPath = $zipPath
    $result.ZipSha256 = $zipSha256
    $result.ZipSha256Path = $zipSha256Path
}
Remove-GeneratedPackageArtifacts -Path $outputPath
Assert-SourceOnlyPackage -Path $outputPath
$result
