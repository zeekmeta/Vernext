#requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [ValidateSet('Sdk', 'Server', 'Publisher')]
    [string[]] $Product,
    [string] $Configuration = 'Release',
    [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [string] $OutputRoot = '',
    [string] $HelperAssetsDirectory = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (!$OutputRoot) { $OutputRoot = Join-Path $repoRoot 'artifacts/products' }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if ($Product -contains 'Publisher' -and (!$IsWindows -or !$RuntimeIdentifier.StartsWith('win-'))) {
    throw 'Publisher must be built on Windows with a Windows RID. Select Server or Sdk on other hosts.'
}
if ($Product -contains 'Sdk' -and !$HelperAssetsDirectory) {
    throw 'Supply HelperAssetsDirectory with signed native assets. Use eng/Verify-Helper.ps1 for a local test package or the SDK workflow for all four RIDs.'
}

function Invoke-Checked {
    param([string] $Command, [string[]] $Arguments)
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Command $($Arguments[0]) failed with exit code $LASTEXITCODE."
    }
}

Push-Location $repoRoot
try {
    foreach ($target in ($Product | Select-Object -Unique)) {
        switch ($target) {
            'Sdk' {
                $assetsDirectory = [IO.Path]::GetFullPath($HelperAssetsDirectory)
                Invoke-Checked 'dotnet' @('pack', 'sdk/src/Vernext.csproj', '-c', $Configuration,
                    "-p:VernextPackageAssetsDirectory=$assetsDirectory", '-o', (Join-Path $OutputRoot 'sdk'),
                    '--artifacts-path', (Join-Path $OutputRoot 'build'), '-warnaserror')
            }
            'Server' {
                Invoke-Checked 'npm' @('--prefix', 'server/web', 'ci')
                Invoke-Checked 'npm' @('--prefix', 'server/web', 'run', 'build')
                Invoke-Checked 'dotnet' @('publish', 'server/src/Vernext.Server.csproj',
                    '-c', $Configuration, '-r', $RuntimeIdentifier, '--self-contained', 'true',
                    '-o', (Join-Path $OutputRoot "server/$RuntimeIdentifier"),
                    '-p:PublishAot=true', '-warnaserror')
            }
            'Publisher' {
                Invoke-Checked 'dotnet' @('publish', 'publisher/src/Vernext.Publisher.csproj',
                    '-c', $Configuration, '-r', $RuntimeIdentifier, '--self-contained', 'true',
                    '-o', (Join-Path $OutputRoot "publisher/$RuntimeIdentifier"),
                    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-warnaserror')
            }
        }
    }
}
finally {
    Pop-Location
}
