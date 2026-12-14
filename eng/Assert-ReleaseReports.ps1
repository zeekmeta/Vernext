#requires -Version 7.0
param(
    [Parameter(Mandatory)] [string] $ReportRoot,
    [Parameter(Mandatory)] [string] $PackageVersion,
    [Parameter(Mandatory)] [ValidatePattern('^[0-9A-F]{64}$')] [Alias('PackageSha256')] [string] $ExpectedPackageSha256
)

$ErrorActionPreference = 'Stop'
$rids = @('win-x64', 'linux-x64', 'osx-arm64', 'osx-x64')
$frameworks = @('net8.0', 'net10.0', 'net11.0')
$modes = @('jit', 'aot')
$artifactNames = @(
    foreach ($rid in $rids) {
        foreach ($tfm in $frameworks) { "nuget-report-$rid-$tfm" }
    }
    'macos-bundle-osx-arm64'
    'macos-bundle-osx-x64'
    'headless-upgrade-win-x64'
    'headless-upgrade-linux-x64'
)

function Read-ReleaseReports {
    param([string] $Artifact, [int] $Count)
    $root = Join-Path $ReportRoot $Artifact
    $files = @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter 'report.json')
    if ($files.Count -ne $Count -or (Get-ChildItem -LiteralPath $root -Recurse -File -Filter 'failed.txt')) {
        throw "Expected $Count successful report(s) in $Artifact."
    }
    foreach ($file in $files) {
        $report = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json -AsHashtable
        if ($report.PackageVersion -cne $PackageVersion) {
            throw "Missing or incorrect package version in $($file.FullName)."
        }
        if ($report.ResolvedPackageSha256 -isnot [string] -or $report.ResolvedPackageSha256 -cne $ExpectedPackageSha256) {
            throw "Missing or incorrect ResolvedPackageSha256 in $($file.FullName)."
        }
        if ($report.Contains('PackageSha256') -and
            ($report.PackageSha256 -isnot [string] -or $report.PackageSha256 -cne $ExpectedPackageSha256)) {
            throw "PackageSha256 differs from the release package in $($file.FullName)."
        }
        $report
    }
}

$missing = @(Compare-Object -ReferenceObject $artifactNames -DifferenceObject @(Get-ChildItem -LiteralPath $ReportRoot -Directory | ForEach-Object Name) -CaseSensitive)
if ($missing.Count) { throw "Missing or unexpected release report artifacts: $($missing.InputObject -join ', ')." }

$results = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($rid in $rids) {
    foreach ($tfm in $frameworks) {
        $report = Read-ReleaseReports "nuget-report-$rid-$tfm" 1
        if ($report.RuntimeIdentifier -cne $rid -or $report.TargetFramework -cne $tfm -or
            ($report.PackageRuntimeIdentifiers -join ',') -cne 'linux-x64,osx-arm64,osx-x64,win-x64' -or
            @($report.Runs).Count -ne $modes.Count) {
            throw "Unexpected NuGet verification report for $rid/$tfm."
        }
        foreach ($run in $report.Runs) {
            $key = "$rid/$tfm/$($run.Mode)"
            if ($run.Mode -cnotin $modes -or $run.Passed -isnot [bool] -or !$run.Passed -or !$results.Add($key)) {
                throw "Failed, duplicate or unexpected primary result: $key"
            }
        }
        foreach ($scenario in @('check-only', 'no-rid', 'jit', 'aot', 'aot-unused', 'aot-optimized')) {
            $status = if ($scenario -eq 'aot-optimized' -and $tfm -ne 'net11.0') { 'notApplicable' } else { 'passed' }
            if ($report.Scenarios[$scenario].Status -cne $status) { throw "Unexpected status for $rid/$tfm/$scenario." }
        }
    }
}
if ($results.Count -ne 24) { throw "Expected 24 unique primary results. Found $($results.Count)." }

foreach ($rid in @('osx-arm64', 'osx-x64')) {
    $report = Read-ReleaseReports "macos-bundle-$rid" 1
    if ($report.RuntimeIdentifier -cne $rid -or $report.OldTargetFramework -cne 'net8.0' -or
        $report.NewTargetFramework -cne 'net11.0' -or $report.PublishMode -cne 'Aot' -or
        $report.Passed -isnot [bool] -or !$report.Passed -or
        $report.MacBundleSignatureVerified -isnot [bool] -or !$report.MacBundleSignatureVerified) {
        throw "Failed macOS bundle verification for $rid."
    }
}
foreach ($rid in @('win-x64', 'linux-x64')) {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($report in (Read-ReleaseReports "headless-upgrade-$rid" $frameworks.Count)) {
        if ($report.RuntimeIdentifier -cne $rid -or $report.OldTargetFramework -cnotin $frameworks -or
            $report.NewTargetFramework -cne 'net11.0' -or $report.PublishMode -cne 'MultiFile' -or
            $report.Passed -isnot [bool] -or !$report.Passed -or !$seen.Add($report.OldTargetFramework)) {
            throw "Failed, duplicate or unexpected headless upgrade for $rid/$($report.OldTargetFramework)."
        }
    }
}
Write-Output 'Verified 24 primary package results, 2 macOS bundle upgrades and 6 headless upgrades for this package.'
