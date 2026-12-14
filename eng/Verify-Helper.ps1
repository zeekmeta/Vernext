#requires -Version 7.0
param([string] $OutputDirectory = '', [switch] $SourceFixtures)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if ($rid -notin @('win-x64', 'linux-x64', 'osx-arm64', 'osx-x64')) { throw "Unsupported verification host: $rid" }
$runRoot = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else {
    Join-Path $repoRoot "artifacts/helper-verification/$([Guid]::NewGuid().ToString('N'))"
}
$build = & (Join-Path $PSScriptRoot 'Build-DirectoryHelper.ps1') -OutputDirectory $runRoot -RuntimeIdentifier $rid -Verify
$helper = $build.HelperPath

& (Join-Path $PSScriptRoot 'Verify-HelperTransactions.ps1') -HelperPath $helper -OutputDirectory (Join-Path $runRoot 'helper-transactions')
& (Join-Path $PSScriptRoot 'Verify-Packages.ps1') -HelperPath $helper -HelperProbePath $build.HelperProbePath -OutputDirectory (Join-Path $runRoot 'package') -SourceFixtures:$SourceFixtures
[ordered]@{
    RuntimeIdentifier = $rid
    Sdk = (& dotnet --version)
    Implementation = $build.Implementation
    Toolchain = $build.Toolchain
    InstallationPassed = $true
    InstallationLog = 'installation.log'
    ArchiveLimitsReport = 'archive-limits/report.json'
    HelperTransactionsReport = 'helper-transactions/report.json'
    SourceFixturesOnly = $SourceFixtures.IsPresent
    HelperBytes = (Get-Item -LiteralPath $helper).Length
    HelperSha256 = (Get-FileHash -LiteralPath $helper -Algorithm SHA256).Hash
    PackageReport = 'package/report.json'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'report.json') -Encoding utf8
Write-Output "Helper verification passed: $runRoot/report.json"
