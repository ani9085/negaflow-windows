[CmdletBinding()]
param(
    [ValidateSet('x64-debug', 'x64-release', 'arm64-debug', 'arm64-release')]
    [string]$Preset = 'x64-debug'
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot

function Resolve-CMake {
    $command = Get-Command cmake -ErrorAction SilentlyContinue
    if ($null -ne $command) {
        return $command.Source
    }

    $candidate = 'C:\Program Files\CMake\bin\cmake.exe'
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        return $candidate
    }

    throw 'cmake.exe was not found. Install CMake or add it to PATH.'
}

Push-Location $projectRoot
try {
    $cmake = Resolve-CMake
    & $cmake --preset $Preset
    if ($LASTEXITCODE -ne 0) {
        throw "CMake configure failed for preset '$Preset'."
    }

    & $cmake --build --preset $Preset
    if ($LASTEXITCODE -ne 0) {
        throw "CMake build failed for preset '$Preset'."
    }
}
finally {
    Pop-Location
}
