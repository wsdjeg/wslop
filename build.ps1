<#
.SYNOPSIS
    Builds and (optionally) publishes wslop.

.DESCRIPTION
    Requires the .NET 10 SDK.  Produces a single self contained wslop.exe for
    Windows x64 that needs no runtime installed on the target machine.

    Copyright (C) 2026 Eric Wong <wsdjeg@outlook.com>
    SPDX-License-Identifier: GPL-3.0-or-later

.EXAMPLE
    .\build.ps1
    .\build.ps1 -Publish
    .\build.ps1 -Publish -OutputDir .\dist
    .\build.ps1 -Test
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$OutputDir = '',
    [switch]$Publish,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root 'src\wslop.csproj'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'dotnet was not found on PATH. Install the .NET 10 SDK from https://dotnet.microsoft.com/download'
}

$sdk = (& dotnet --version)
Write-Host "dotnet SDK: $sdk" -ForegroundColor Cyan

if ($Publish) {
    $publishArgs = @(
        'publish', $project,
        '-c', $Configuration,
        '-r', 'win-x64',
        '--self-contained', 'true',
        '-p:PublishSingleFile=true',
        '-p:PublishReadyToRun=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:DebugType=embedded',
        '-p:PublishProfile=win-x64'
    )

    if ($OutputDir) {
        $publishArgs += @('-o', $OutputDir)
    }

    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

    $exe = $null
    if ($OutputDir) { $exe = Join-Path $OutputDir 'wslop.exe' }
    else { $exe = Join-Path $root "src\bin\$Configuration\net10.0-windows\win-x64\publish\wslop.exe" }

    if (Test-Path $exe) {
        $size = [math]::Round((Get-Item $exe).Length / 1MB, 2)
        Write-Host "Published: $exe ($size MB)" -ForegroundColor Green
    }
}
else {
    & dotnet build $project -c $Configuration
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

    Write-Host 'Build succeeded.' -ForegroundColor Green
}

if ($Test) {
    $exe = if ($OutputDir) { Join-Path $OutputDir 'wslop.exe' }
           else { Join-Path $root "src\bin\$Configuration\net10.0-windows\win-x64\wslop.exe" }

    if (-not (Test-Path $exe)) {
        throw "wslop.exe not found at $exe - build with -Publish first, or check the configuration."
    }

    Write-Host 'Running self test...' -ForegroundColor Cyan
    & $exe --self-test
    if ($LASTEXITCODE -ne 0) { throw "self test failed ($LASTEXITCODE)" }
}

