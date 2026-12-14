#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'PackagePath')]
param(
    [Parameter(Mandatory, ParameterSetName = 'PackagePath')]
    [string] $PackagePath,
    [Parameter(Mandatory, ParameterSetName = 'PackageSource')]
    [string] $PackageVersion,
    [Parameter(Mandatory, ParameterSetName = 'PackageSource')]
    [string] $PackageSource,
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $OldTfm = 'net8.0',
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $NewTfm = 'net11.0',
    [string] $OutputRoot = ''
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'UpgradeVerification.ps1')
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if ($rid -notin @('win-x64', 'linux-x64')) { throw "Unsupported headless verification host: $rid" }
$repoRoot = Split-Path -Parent $PSScriptRoot
$runId = [Guid]::NewGuid().ToString('N')
$runRoot = if ($OutputRoot) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot) }
    else { Join-Path $repoRoot "artifacts/headless-upgrade/$runId" }
if (Test-Path -LiteralPath $runRoot) { throw "Verification output must be a new directory: $runRoot" }
$source = Join-Path $runRoot 'packages'
New-Item -ItemType Directory -Path $source -Force | Out-Null
Write-Output "Headless verification directory: $runRoot"

function Invoke-DotNet {
    param([string[]] $CommandArguments)
    & dotnet @CommandArguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($CommandArguments[0]) failed: $LASTEXITCODE" }
}

if ($PackagePath) {
    $PackagePath = (Resolve-Path -LiteralPath $PackagePath).Path
}
else {
    if ($PackageVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?$') { throw 'Specify an exact Vernext package version.' }
    $candidate = Resolve-VernextPackageSource $PackageSource $PackageVersion
    if ($candidate.PackagePath) {
        $PackagePath = $candidate.PackagePath
    }
    else {
        # 独立下载候选包，保留输入原件，再用另一个缓存还原两个消费项目。
        $downloadProject = Join-Path $runRoot 'DownloadCandidate.csproj'
        $downloadCache = Join-Path $runRoot 'download-cache'
        [IO.File]::WriteAllText($downloadProject, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
  <ItemGroup><PackageDownload Include="Vernext" Version="[$PackageVersion]" /></ItemGroup>
</Project>
"@)
        Invoke-DotNet @('restore', $downloadProject, '--source', $PackageSource,
            "-p:RestorePackagesPath=$downloadCache", '--artifacts-path', (Join-Path $runRoot 'build/download'))
        $normalized = $PackageVersion.ToLowerInvariant()
        $PackagePath = Join-Path $downloadCache "vernext/$normalized/vernext.$normalized.nupkg"
    }
}
$archive = [IO.Compression.ZipFile]::OpenRead($PackagePath)
try {
    $spec = $archive.GetEntry('Vernext.nuspec')
    if (!$spec) { throw 'Expected a Vernext package.' }
    $reader = [IO.StreamReader]::new($spec.Open())
    try { $version = ([xml] $reader.ReadToEnd()).package.metadata.version }
    finally { $reader.Dispose() }
}
finally { $archive.Dispose() }
if ($PackageVersion -and $version -ine $PackageVersion) { throw "Package version $version differs from $PackageVersion." }
$inputHash = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
Copy-Item -LiteralPath $PackagePath -Destination (Join-Path $source "Vernext.$version.nupkg")

$probe = Join-Path $repoRoot 'sdk/probes/Vernext.PackageProbe/Vernext.PackageProbe.csproj'
$install = Join-Path $runRoot 'app'
$updated = Join-Path $runRoot 'new'
$evidence = Join-Path $runRoot 'evidence'
New-Item -ItemType Directory -Path $evidence | Out-Null
$entry = if ($IsWindows) { 'Vernext.PackageProbe.exe' } else { 'Vernext.PackageProbe' }
$executable = Join-Path $install $entry
$packageCache = Join-Path $runRoot 'nuget'
foreach ($build in @(
    @{ Stage = 'old'; Version = '1.0.0'; Tfm = $OldTfm; Directory = $install }
    @{ Stage = 'new'; Version = '2.0.0'; Tfm = $NewTfm; Directory = $updated }
)) {
    Invoke-DotNet @('publish', $probe, '-c', 'Release', '-r', $rid, '--self-contained', 'true',
        '-p:PublishSingleFile=false', '-p:PublishAot=false', "-p:Version=$($build.Version)",
        "-p:VernextProbeTargetFramework=$($build.Tfm)", "-p:VernextProbeVersion=$version",
        "-p:RestorePackagesPath=$packageCache", "-p:RestoreAdditionalProjectSources=$source",
        '--artifacts-path', (Join-Path $runRoot "build/$($build.Stage)"), '-o', $build.Directory, '-warnaserror')
    Assert-MultiFilePublish $build.Directory 'Vernext.PackageProbe'
}
$resolvedHash = Get-RestoredVernextPackageHash $packageCache $version $PackagePath
if ($resolvedHash -cne $inputHash) { throw 'The restored package differs from the recorded input hash.' }

$legacy = Join-Path $runRoot 'legacy'
New-Item -ItemType Directory -Path $legacy | Out-Null
$legacyProject = Join-Path $legacy 'Vernext.LegacyOnly.csproj'
[IO.File]::WriteAllText($legacyProject, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>$OldTfm</TargetFramework></PropertyGroup>
</Project>
"@)
[IO.File]::WriteAllText((Join-Path $legacy 'Marker.cs'), 'namespace Vernext.LegacyOnly; internal sealed class Marker { }')
$legacyOutput = Join-Path $legacy 'output'
Invoke-DotNet @('build', $legacyProject, '-c', 'Release', '-o', $legacyOutput, "-p:RestorePackagesPath=$packageCache",
    '--artifacts-path', (Join-Path $runRoot 'build/legacy'), '-warnaserror')
Copy-Item -LiteralPath (Join-Path $legacyOutput 'Vernext.LegacyOnly.dll') -Destination $install
$oldFiles = Get-UpgradeFileHashes $install
New-Item -ItemType Directory -Path (Join-Path $install 'logs') | Out-Null
[IO.File]::WriteAllText((Join-Path $install 'settings.txt'), 'original local settings')
[IO.File]::WriteAllText((Join-Path $install 'logs/keep.txt'), 'keep log')
[IO.File]::WriteAllText((Join-Path $updated 'settings.txt'), 'package default settings')
New-Item -ItemType Directory -Path (Join-Path $updated 'logs') | Out-Null
[IO.File]::WriteAllText((Join-Path $updated 'logs/keep.txt'), 'package default log')
$newFiles = Get-UpgradeFileHashes $updated
$archivePath = Join-Path $runRoot 'update.zip'
if ($IsWindows) {
    [IO.Compression.ZipFile]::CreateFromDirectory($updated, $archivePath)
}
else {
    # 用 Info-ZIP 在归档中保留 Linux apphost 的执行权限。
    Push-Location -LiteralPath $updated
    try {
        & zip -q -r $archivePath .
        if ($LASTEXITCODE -ne 0) { throw 'Creating the Linux update ZIP failed.' }
    }
    finally { Pop-Location }
}
$archiveHash = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
@{ version = '2.0.0'; url = 'update.zip'; sha256 = $archiveHash; size = (Get-Item -LiteralPath $archivePath).Length } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'update.json') -Encoding utf8NoBOM

$elapsed = [Diagnostics.Stopwatch]::StartNew()
$server = Start-UpgradeFeed $runRoot
$application = $null
try {
    $feedUrl = Wait-UpgradeFeed $server $runRoot
    $start = [Diagnostics.ProcessStartInfo]::new($executable)
    $start.WorkingDirectory = $runRoot
    $start.UseShellExecute = $false
    foreach ($argument in @('--headless-upgrade', $feedUrl, $install, $evidence)) { $start.ArgumentList.Add($argument) }
    $application = [Diagnostics.Process]::Start($start)
    $deadline = [DateTime]::UtcNow.AddMinutes(5)
    $passed = Join-Path $evidence 'passed.txt'
    $failed = Join-Path $evidence 'failed.txt'
    while (!(Test-Path -LiteralPath $passed) -or !$application.HasExited) {
        if ($application.HasExited -and $application.ExitCode -ne 0) { throw "Old probe exited with code $($application.ExitCode). Inspect $evidence" }
        if (Test-Path -LiteralPath $failed) { throw [IO.File]::ReadAllText($failed) }
        if ([DateTime]::UtcNow -gt $deadline) { throw "Headless upgrade timed out. Inspect $runRoot" }
        Start-Sleep -Milliseconds 100
    }
    if ($application.ExitCode -ne 0 -or [IO.File]::ReadAllText((Join-Path $evidence 'committed.txt')) -cne 'Started') {
        throw 'The old probe did not commit and exit normally.'
    }
    $oldRuntime = Read-UpgradeRuntime (Join-Path $evidence 'old-runtime.json') $OldTfm '1.0.0' $executable
    $newRuntime = Read-UpgradeRuntime (Join-Path $evidence 'new-runtime.json') $NewTfm '2.0.0' $executable
    if ($oldRuntime.processId -ne $application.Id -or $newRuntime.processId -le 0 -or $newRuntime.processId -eq $application.Id -or
        $oldRuntime.runtimeIdentifier -cne $rid -or $newRuntime.runtimeIdentifier -cne $rid -or
        $oldRuntime.isDynamicCodeSupported -cne $true -or $newRuntime.isDynamicCodeSupported -cne $true -or
        $oldRuntime.loadedAssemblies -notcontains 'Vernext.PackageProbe' -or $newRuntime.loadedAssemblies -notcontains 'Vernext.PackageProbe') {
        throw 'The probe did not report distinct self-contained JIT processes on the expected host.'
    }
    $newExitCode = $null
    $newProcess = Get-Process -Id $newRuntime.processId -ErrorAction SilentlyContinue
    if ($newProcess) {
        try {
            $processPath = $newProcess.Path
            $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
            # PID 已被其他程序复用时，原探针已经退出。路径不可用时仍等待进程结束。
            if (!$processPath -or [string]::Equals($processPath, $executable, $comparison)) {
                if ($IsWindows) {
                    # 提前持有句柄，以便进程退出后仍可查询退出码。
                    try { $null = $newProcess.Handle }
                    catch [ComponentModel.Win32Exception], [InvalidOperationException] { }
                }
                if (!$newProcess.WaitForExit(15000)) { throw 'The restarted probe did not exit normally.' }
                try { $newExitCode = $newProcess.ExitCode }
                catch [ComponentModel.Win32Exception], [InvalidOperationException] { } # 进程对象可能无法提供退出码。
            }
        }
        finally { $newProcess.Dispose() }
    }
    if (Test-Path -LiteralPath $failed) { throw [IO.File]::ReadAllText($failed) }
    if ($null -ne $newExitCode -and $newExitCode -ne 0) { throw "The restarted probe exited with code $newExitCode." }
    $files = Assert-UpgradeFiles $install $newFiles $oldFiles $newRuntime @{
        'settings.txt' = 'original local settings'; 'logs/keep.txt' = 'keep log'
    }
    if ($files.OldOnlyFiles -notcontains 'Vernext.LegacyOnly.dll' -or
        $files.OldOnlyAssemblies -notcontains 'Vernext.LegacyOnly' -or
        $oldRuntime.loadedAssemblies -notcontains 'Vernext.LegacyOnly' -or
        $newRuntime.loadedAssemblies -contains 'Vernext.LegacyOnly') {
        throw 'The legacy assembly must be loaded by the old process, preserved on disk and absent from the new process.'
    }
    [ordered]@{
        Passed = $true; RuntimeIdentifier = $rid; PublishMode = 'MultiFile'
        PackageVersion = $version; PackageSha256 = $inputHash; ResolvedPackageSha256 = $resolvedHash
        OldTargetFramework = $OldTfm; NewTargetFramework = $NewTfm; TargetFramework = $NewTfm
        OldRuntime = $oldRuntime; NewRuntime = $newRuntime
        ArchiveSha256 = $archiveHash; Files = $files
        CloseVetoPassed = $true; CancellationPassed = $true; RestartPassed = $true
        DurationSeconds = [Math]::Round($elapsed.Elapsed.TotalSeconds, 3)
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $runRoot 'report.json') -Encoding utf8NoBOM
    Write-Output "Headless upgrade passed: $runRoot/report.json"
}
finally {
    Stop-Job $server
    Remove-Job $server
    if ($application) {
        if (!$application.HasExited) { Stop-Process -InputObject $application -ErrorAction SilentlyContinue }
        $application.Dispose()
    }
    Get-Process -Name 'Vernext.PackageProbe' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $executable } | Stop-Process -ErrorAction SilentlyContinue
}
