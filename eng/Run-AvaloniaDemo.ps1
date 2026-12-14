#requires -Version 7.0
param(
    [string] $PackageVersion,
    [string] $PackageSource,
    [switch] $Aot,
    [switch] $Verify,
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $OldTfm = 'net8.0',
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $NewTfm = '',
    [switch] $MultiFile
)

$ErrorActionPreference = 'Stop'
if ($Aot -and $MultiFile) { throw 'Choose either -Aot or -MultiFile.' }
if (!$NewTfm) { $NewTfm = $OldTfm }
. (Join-Path $PSScriptRoot 'UpgradeVerification.ps1')
$publishMode = if ($Aot) { 'Aot' } elseif ($MultiFile) { 'MultiFile' } else { 'SingleFile' }
$publishSingleFile = ($publishMode -eq 'SingleFile').ToString().ToLowerInvariant()
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if ($rid -notin @('win-x64', 'osx-arm64', 'osx-x64')) { throw "Unsupported desktop verification host: $rid" }
$repoRoot = Split-Path -Parent $PSScriptRoot
$runRoot = Join-Path $repoRoot ('artifacts/avalonia-demo/' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
Write-Output "Demo directory: $runRoot"

function Invoke-DotNet {
    param([string[]] $CommandArguments)
    & dotnet @CommandArguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($CommandArguments[0]) failed: $LASTEXITCODE" }
}

$sample = Join-Path $repoRoot 'samples/Vernext.Avalonia/Vernext.Avalonia.csproj'
if (-not $PackageVersion) {
    $PackageVersion = Invoke-DotNet @('msbuild', $sample, '-nologo', '-getProperty:VernextSampleVersion')
}
Write-Output "Vernext package: $PackageVersion"
$candidate = Resolve-VernextPackageSource $PackageSource $PackageVersion $runRoot
$packageArguments = @("-p:VernextSampleVersion=$PackageVersion")
$packageCache = if ($PackageSource -or $Verify) { Join-Path $runRoot 'nuget' }
if ($packageCache) { $packageArguments += "-p:RestorePackagesPath=$packageCache" }
if ($candidate.Source) { $packageArguments += "-p:RestoreAdditionalProjectSources=$($candidate.Source)" }

$entry = if ($IsMacOS) { 'Contents/MacOS/Vernext.Avalonia' } else { 'Vernext.Avalonia.exe' }
foreach ($version in @('1.0.0', '2.0.0')) {
    $tfm = if ($version -eq '1.0.0') { $OldTfm } else { $NewTfm }
    $destination = Join-Path $runRoot "$version/app"
    if ($IsMacOS) { $destination = Join-Path $runRoot "$version/Vernext.Avalonia.app/Contents/MacOS" }
    Invoke-DotNet (@('publish', $sample, '-c', 'Release', '-r', $rid, '--self-contained', 'true',
        "-p:Version=$version", "-p:VernextSampleTargetFramework=$tfm",
        "-p:PublishAot=$($Aot.IsPresent.ToString().ToLowerInvariant())", "-p:PublishSingleFile=$publishSingleFile",
        '--artifacts-path', (Join-Path $runRoot "build/$version"), '-o', $destination) + $packageArguments)
    if ($MultiFile) { Assert-MultiFilePublish $destination 'Vernext.Avalonia' }
    # 不同版本和不同轮次的中间产物隔离；归档前核对最终入口，防止旧构建混入新包。
    if ($IsMacOS) {
        $symbols = Join-Path $runRoot "symbols/$version"
        New-Item -ItemType Directory -Path $symbols -Force | Out-Null
        Get-ChildItem -LiteralPath $destination | Where-Object { $_.Extension -in @('.pdb', '.dsym') } |
            Move-Item -Destination $symbols
        $publishedVersion = & (Join-Path $destination 'Vernext.Avalonia') --version
        if ($LASTEXITCODE -ne 0 -or $publishedVersion -ne $version) { throw "Expected $version, but the published executable contains $publishedVersion." }
        $plist = @"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>Vernext.Avalonia</string>
<key>CFBundleIdentifier</key><string>dev.vernext.avalonia-demo</string>
<key>CFBundleName</key><string>Vernext Avalonia Demo</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>$version</string>
<key>CFBundleVersion</key><string>$version</string>
<key>NSHighResolutionCapable</key><true/>
</dict></plist>
"@
        [IO.File]::WriteAllText((Join-Path (Split-Path $destination) 'Info.plist'), $plist)
    }
    else {
        $publishedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $destination $entry)).FileVersion
        if ($publishedVersion -ne "$version.0") { throw "Expected $version.0, but the published executable contains $publishedVersion." }
    }
}

$resolvedHash = if ($packageCache) { Get-RestoredVernextPackageHash $packageCache $PackageVersion $candidate.PackagePath }

# 更新安装目标和所有演练数据都在本次唯一目录内，不操作真实应用。
$appName = if ($IsMacOS) { 'Vernext.Avalonia.app' } else { 'app' }
$installation = Join-Path $runRoot $appName
Copy-Item -LiteralPath (Join-Path $runRoot "1.0.0/$appName") -Destination $installation -Recurse
$dataDirectory = if ($IsMacOS) { Join-Path $runRoot 'data' } else { $installation }
New-Item -ItemType Directory -Path $dataDirectory -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $dataDirectory 'settings.txt'), 'original local settings')
$obsolete = Join-Path $installation $(if ($IsMacOS) { 'Contents/Resources/obsolete.txt' } else { 'obsolete.txt' })
New-Item -ItemType Directory -Path (Split-Path $obsolete) -Force | Out-Null
[IO.File]::WriteAllText($obsolete, 'remove me')
New-Item -ItemType Directory -Path (Join-Path $dataDirectory 'logs') | Out-Null
[IO.File]::WriteAllText((Join-Path $dataDirectory 'logs/keep.txt'), 'keep log')
$updated = Join-Path $runRoot "2.0.0/$appName"
if ($IsMacOS) {
    # 只签 bundle，不重签已带 Vernext .sig 的 helper；本地 ad-hoc 签名不代表发行公证。
    foreach ($bundle in @($installation, $updated)) {
        $resources = Join-Path $bundle 'Contents/Resources'
        New-Item -ItemType Directory -Path $resources -Force | Out-Null
        foreach ($library in Get-ChildItem -LiteralPath (Join-Path $bundle 'Contents/MacOS') -Filter '*.dylib') {
            & codesign --force --sign - $library.FullName
            if ($LASTEXITCODE -ne 0) { throw "Native library signing failed: $($library.Name)" }
        }
        & codesign --force --sign - $bundle
        if ($LASTEXITCODE -ne 0) { throw "Bundle signing failed: $bundle" }
        & codesign --verify --strict $bundle
        if ($LASTEXITCODE -ne 0) { throw "Bundle signature verification failed: $bundle" }
    }
}
else {
    [IO.File]::WriteAllText((Join-Path $updated 'settings.txt'), 'package default settings')
}
$oldFiles = if ($Verify -and $MultiFile) { Get-UpgradeFileHashes $installation }
$newFiles = if ($Verify) { Get-UpgradeFileHashes $updated }
$archivePath = Join-Path $runRoot 'update.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($updated, $archivePath)
@{
    version = '2.0.0'; url = 'update.zip'; sha256 = (Get-FileHash -LiteralPath $archivePath).Hash
    size = (Get-Item -LiteralPath $archivePath).Length
    notes = '升级到 2.0.0，保留本地配置与日志。'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'update.json') -Encoding utf8NoBOM

$server = Start-UpgradeFeed $runRoot
$executable = Join-Path $installation $entry
try {
    $feedUrl = Wait-UpgradeFeed $server $runRoot
    $start = [Diagnostics.ProcessStartInfo]::new($executable)
    $start.UseShellExecute = $false
    $start.ArgumentList.Add('--feed')
    $start.ArgumentList.Add($feedUrl)
    $start.ArgumentList.Add('--data')
    $start.ArgumentList.Add($dataDirectory)
    if ($Verify) { $start.ArgumentList.Add('--verify'); $start.ArgumentList.Add($runRoot) }
    if ($Verify) {
        $start.ArgumentList.Add('--hold-lease')
        $leaseHolder = [Diagnostics.Process]::Start($start)
        $start.ArgumentList.Remove('--hold-lease') | Out-Null
        $deadline = [DateTime]::UtcNow.AddSeconds(30)
        while (-not (Test-Path -LiteralPath (Join-Path $runRoot 'lease-ready.txt'))) {
            if ($leaseHolder.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'The second desktop instance did not start.' }
            Start-Sleep -Milliseconds 100
        }
    }
    $application = [Diagnostics.Process]::Start($start)
    if ($Verify) {
        $deadline = [DateTime]::UtcNow.AddMinutes(3)
        $retriedAfterBusy = $false
        while (-not (Test-Path -LiteralPath (Join-Path $runRoot 'passed.txt'))) {
            if (Test-Path -LiteralPath (Join-Path $runRoot 'failed.txt')) { throw [IO.File]::ReadAllText((Join-Path $runRoot 'failed.txt')) }
            if ($application.HasExited -and $application.ExitCode -ne 0) { throw "The desktop application exited with code $($application.ExitCode)." }
            if (-not $retriedAfterBusy -and $application.HasExited -and $leaseHolder.HasExited -and
                (Test-Path -LiteralPath (Join-Path $runRoot 'busy-passed.txt'))) {
                $retriedAfterBusy = $true
                $application.Dispose()
                $application = [Diagnostics.Process]::Start($start)
            }
            if ([DateTime]::UtcNow -gt $deadline) { throw "Desktop verification timed out. Inspect $runRoot" }
            Start-Sleep -Milliseconds 200
        }
        if (-not $retriedAfterBusy) { throw 'The multi-instance refusal scenario did not complete.' }
        if ($IsMacOS) {
            if (Test-Path -LiteralPath $obsolete) { throw 'The obsolete file survived macOS bundle replacement.' }
            & codesign --verify --strict $installation
            if ($LASTEXITCODE -ne 0) { throw 'The updated bundle signature is invalid.' }
        }
        # 新版窗口也必须走正常退出；超时才由 finally 回收本轮进程。
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while (@(Get-Process -Name 'Vernext.Avalonia' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $executable }).Count -gt 0) {
            if ([DateTime]::UtcNow -gt $deadline) { throw 'The verified desktop application did not exit normally.' }
            Start-Sleep -Milliseconds 100
        }
        $oldRuntime = Read-UpgradeRuntime (Join-Path $runRoot 'old-runtime.json') $OldTfm '1.0.0' $executable
        $newRuntime = Read-UpgradeRuntime (Join-Path $runRoot 'new-runtime.json') $NewTfm '2.0.0' $executable
        $preserved = if ($IsMacOS) { @{} } else { @{ 'settings.txt' = 'saved after preparation'; 'logs/keep.txt' = 'keep log' } }
        $files = Assert-UpgradeFiles $installation $newFiles $oldFiles $newRuntime $preserved -RemoveOldOnly:$IsMacOS
        [ordered]@{
            PackageVersion = $PackageVersion; ResolvedPackageSha256 = $resolvedHash
            AvaloniaVersion = '12.1.2'; TargetFramework = $NewTfm; OldTargetFramework = $OldTfm; NewTargetFramework = $NewTfm
            PublishMode = $publishMode; OldRuntime = $oldRuntime; NewRuntime = $newRuntime; Files = $files
            RuntimeIdentifier = $rid; NativeAot = $Aot.IsPresent
            Passed = $true; SourceRevision = (& git -C $repoRoot rev-parse HEAD)
            MacBundleSignatureVerified = $IsMacOS
            MultiInstancePassed = $true; CloseVetoPassed = $true; SaveFailurePassed = $true; PreparationCancellationPassed = $true
            HasLocalChanges = [bool](& git -C $repoRoot status --porcelain)
            Result = [IO.File]::ReadAllText((Join-Path $runRoot 'passed.txt'))
        } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $runRoot 'report.json') -Encoding utf8
        Write-Output "Desktop verification passed: $runRoot"
    }
    else {
        Write-Output "Local ZIP: $archivePath"
        Read-Host '操作示例窗口；完成后按 Enter 停止本地更新源' | Out-Null
    }
}
finally {
    Stop-Job $server
    Remove-Job $server
    if ($Verify) {
        # 只结束本轮安装目录内的演练进程；不按进程名终止其他示例或真实应用。
        Get-Process -Name 'Vernext.Avalonia' -ErrorAction SilentlyContinue |
            Where-Object { $_.Path -eq $executable } | Stop-Process -ErrorAction SilentlyContinue
    }
}
