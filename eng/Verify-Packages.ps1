#requires -Version 7.0
param(
    [string] $PackagePath = '',
    [string] $OutputDirectory = '',
    [string] $HelperPath = '',
    [string] $HelperProbePath = '',
    [switch] $SourceFixtures,
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $TargetFramework = 'net8.0',
    [switch] $CheckOptimizedPublish
)

$ErrorActionPreference = 'Stop'
$rid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
if ($rid -notin @('win-x64', 'linux-x64', 'osx-arm64', 'osx-x64')) { throw "Unsupported verification host: $rid" }
$suffix = if ($IsWindows) { '.exe' } else { '' }
$helperName = "Vernext.Directory.Helper$suffix"
$reusePackage = [bool] $PackagePath
if ($SourceFixtures -and $reusePackage) { throw 'Source fixtures require an isolated test key, not a release package.' }
if ($HelperPath -and $reusePackage) { throw 'A helper candidate must be verified in a newly built package.' }

$repoRoot = Split-Path -Parent $PSScriptRoot
$probeVersion = '0.1.0-probe.' + [Guid]::NewGuid().ToString('N')
$runRoot = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $repoRoot "artifacts/package-verification/$probeVersion" }
if (Test-Path -LiteralPath $runRoot) { throw "Verification output must be a new directory: $runRoot" }
$packageSource = Join-Path $runRoot 'packages'
$probeProject = Join-Path $repoRoot 'sdk/probes/Vernext.PackageProbe/Vernext.PackageProbe.csproj'
New-Item -ItemType Directory -Path $packageSource -Force | Out-Null

function Invoke-DotNet {
    param([string[]] $CommandArguments)
    & dotnet @CommandArguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($CommandArguments[0]) failed with exit code $LASTEXITCODE."
    }
}

$retainedHelper = $null
$unresponsiveHelper = $null
if (!$reusePackage) {
    $assetsDirectory = Join-Path $runRoot 'assets'
    $testKeyPath = Join-Path $runRoot 'test-signing-key.pem'
    $testKey = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        # 每轮只生成候选包测试密钥，不作为正式发布密钥，也不写入包。
        [IO.File]::WriteAllText($testKeyPath, $testKey.ExportPkcs8PrivateKeyPem())
        & (Join-Path $PSScriptRoot 'Publish-DirectoryHelper.ps1') -SigningKeyPath $testKeyPath -AssetsDirectory $assetsDirectory -HelperPath $HelperPath

        # PE/ELF 可附加字节；macOS 使用原字节，不能破坏 Mach-O 的平台签名。
        $retainedHelper = Join-Path $runRoot "retained-helper$suffix"
        $originalHelper = Join-Path $assetsDirectory "runtimes/$rid/native/$helperName"
        $retainedBytes = [IO.File]::ReadAllBytes($originalHelper)
        if (!$IsMacOS) { $retainedBytes = [byte[]]($retainedBytes + [byte]0) }
        [IO.File]::WriteAllBytes($retainedHelper, $retainedBytes)
        [IO.File]::WriteAllBytes("$retainedHelper.sig", $testKey.SignData($retainedBytes,
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation))

        # 独立的已签名测试进程，验证没有接受确认时 SDK 不报告 Started，并结束进程后清理。
        if (!$HelperProbePath) {
            $helperProbeDirectory = Join-Path $runRoot 'helper-probe'
            Invoke-DotNet -CommandArguments @('publish', (Join-Path $repoRoot 'sdk/probes/Vernext.HelperProbe/Vernext.HelperProbe.csproj'),
                '-c', 'Release', '-r', $rid, '-o', $helperProbeDirectory, '--artifacts-path', (Join-Path $runRoot 'build'), '-warnaserror')
            $HelperProbePath = Join-Path $helperProbeDirectory "Vernext.HelperProbe$suffix"
        }
        $unresponsiveHelper = Join-Path $runRoot "unresponsive-helper$suffix"
        Copy-Item -LiteralPath $HelperProbePath -Destination $unresponsiveHelper
        [IO.File]::WriteAllBytes("$unresponsiveHelper.sig", $testKey.SignData([IO.File]::ReadAllBytes($unresponsiveHelper),
            [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation))
    }
    finally {
        $testKey.Dispose()
        Remove-Item -LiteralPath $testKeyPath -ErrorAction SilentlyContinue
    }

    if ($SourceFixtures) {
        # 只验证需要私钥的替代 helper / 无响应进程；完整 JIT/AOT 消费留给最终候选包。
        $fixtureDirectory = Join-Path $runRoot 'fixtures'
        Invoke-DotNet -CommandArguments @('publish', (Join-Path $repoRoot 'sdk/probes/Vernext.DirectoryExecutorProbe'),
            '-c', 'Release', '-o', $fixtureDirectory, '--artifacts-path', (Join-Path $runRoot 'build'),
            "-p:VernextPackageAssetsDirectory=$assetsDirectory", '-warnaserror')
        Invoke-DotNet -CommandArguments @((Join-Path $fixtureDirectory 'Vernext.DirectoryExecutorProbe.dll'),
            '--source-fixtures', $originalHelper, $retainedHelper, $unresponsiveHelper)
        [ordered]@{ RuntimeIdentifier = $rid; SourceFixturesPassed = $true; DifferentRetainedBinary = !$IsMacOS } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot 'report.json')
        Write-Output "Source fixtures passed: $runRoot/report.json"
        return
    }

    Invoke-DotNet -CommandArguments @(
        'pack', (Join-Path $repoRoot 'sdk/src/Vernext.csproj'),
        '-c', 'Release', "-p:Version=$probeVersion", "-p:VernextPackageAssetsDirectory=$assetsDirectory", '-o', $packageSource,
        '--artifacts-path', (Join-Path $runRoot 'sdk-build'), '-warnaserror'
    )

    $PackagePath = Join-Path $packageSource "Vernext.$probeVersion.nupkg"
}
else {
    $PackagePath = [IO.Path]::GetFullPath($PackagePath)
    Copy-Item -LiteralPath $PackagePath -Destination $packageSource
}
$archive = [IO.Compression.ZipFile]::OpenRead($packagePath)
try {
    $spec = $archive.GetEntry('Vernext.nuspec')
    if ($null -eq $spec) { throw 'Expected a Vernext package.' }
    $reader = [IO.StreamReader]::new($spec.Open())
    try { $probeVersion = ([xml] $reader.ReadToEnd()).package.metadata.version }
    finally { $reader.Dispose() }
    $packageRids = @($archive.Entries | Where-Object { $_.FullName.StartsWith('tools/') } |
        ForEach-Object { $_.FullName.Split('/')[1] } | Sort-Object -Unique)
    $assemblies = @($archive.Entries | Where-Object { $_.FullName.EndsWith('.dll') })
    if ($assemblies.Count -ne 1 -or $assemblies[0].FullName -ne 'lib/net8.0/Vernext.dll') {
        throw 'The package must contain exactly one managed assembly: Vernext.dll.'
    }
    $assemblyStream = $assemblies[0].Open()
    $memory = [IO.MemoryStream]::new()
    try { $assemblyStream.CopyTo($memory); $sdk = [Reflection.Assembly]::Load($memory.ToArray()) }
    finally { $memory.Dispose(); $assemblyStream.Dispose() }
    $resource = 'Vernext.Windows.Vernext.Directory.Helper.exe'
    if ($sdk.GetManifestResourceNames() -contains $resource) { $packageRids += 'win-x64' }
    $referenceDirectory = Join-Path $runRoot 'reference'
    New-Item -ItemType Directory -Path $referenceDirectory | Out-Null
    $referenceHelper = Join-Path $referenceDirectory $helperName
    foreach ($extension in @('', '.sig')) {
        $stream = if ($IsWindows) { ,$sdk.GetManifestResourceStream("$resource$extension") }
            else { ,$archive.GetEntry("tools/$rid/native/$helperName$extension").Open() }
        if (!$stream) { throw "Missing signed $rid helper asset." }
        $output = [IO.File]::Create("$referenceHelper$extension")
        try { $stream.CopyTo($output) } finally { $output.Dispose(); $stream.Dispose() }
    }
    if ((Get-Item -LiteralPath "$referenceHelper.sig").Length -ne 64) { throw 'Missing helper signature.' }
    if (!$IsWindows) { [IO.File]::SetUnixFileMode($referenceHelper, [IO.UnixFileMode]'UserRead,UserWrite,UserExecute') }
    if ($archive.Entries.FullName -match '(^|/)Vernext\.Directory\.Helper\.exe(\.sig)?$') { throw 'Loose Windows helper in package.' }
    if (@($archive.Entries | Where-Object { $_.FullName.EndsWith('.pem') -or $_.FullName.EndsWith('.der') }).Count -ne 0) {
        throw 'Keys must not be distributed as loose package files.'
    }
    # 检查传入包的实际许可，不重新选择或构建 helper；两种实现不得混装。
    $dotnetNotices = @($archive.Entries | Where-Object { $_.FullName.StartsWith('licenses/Vernext.DotNet.') })
    if ($archive.GetEntry('licenses/Vernext.Rust.Notices.html') -or $archive.GetEntry('licenses/Vernext.ThirdPartyNotices.txt')) {
        if ($dotnetNotices.Count) { throw 'A package must not mix Rust and C# helper assets.' }
        $helperNotices = @('Vernext.Rust.Notices.html', 'Vernext.ThirdPartyNotices.txt')
    }
    else {
        $helperNotices = foreach ($packageRid in $packageRids) {
            "Vernext.DotNet.$packageRid.LICENSE.txt"
            "Vernext.DotNet.$packageRid.Notices.txt"
        }
    }
    foreach ($noticeName in @('Vernext.LICENSE.txt') + $helperNotices) {
        $noticeEntry = $archive.GetEntry("licenses/$noticeName")
        if ($null -eq $noticeEntry -or $noticeEntry.Length -eq 0) { throw "Missing license or notices: $noticeName" }
    }
    $noticeEntries = @($archive.Entries | Where-Object { $_.FullName.StartsWith('licenses/') -and $_.Name })
    $noticeNames = @($noticeEntries | ForEach-Object Name)
    $helperBytes = (Get-Item -LiteralPath $referenceHelper).Length
    $helperHash = (Get-FileHash -LiteralPath $referenceHelper -Algorithm SHA256).Hash
    $signatureHash = (Get-FileHash -LiteralPath "$referenceHelper.sig" -Algorithm SHA256).Hash
    # 用同一候选包中的原始声明重建文本，随后核对各个发布成品的离线入口及裁剪后的字节。
    $noticeDirectory = Join-Path $referenceDirectory 'licenses'
    New-Item -ItemType Directory -Path $noticeDirectory | Out-Null
    foreach ($entry in $noticeEntries) {
        $name = $entry.Name
        $path = if ($name -eq 'Vernext.LICENSE.txt') { Join-Path $referenceDirectory 'LICENSE.txt' } else { Join-Path $noticeDirectory $name }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path)
    }
    if ($IsWindows -and (Get-Command py -ErrorAction SilentlyContinue)) {
        & py -3 (Join-Path $PSScriptRoot 'Build-LicenseText.py') $referenceDirectory (Join-Path $referenceDirectory 'LICENSE.txt')
    } else {
        & python3 (Join-Path $PSScriptRoot 'Build-LicenseText.py') $referenceDirectory (Join-Path $referenceDirectory 'LICENSE.txt')
    }
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read the package license originals.' }
    $expectedText = Join-Path $referenceDirectory 'license-text.txt'
}
finally { $archive.Dispose() }

function Assert-PublishedNotices {
    param([string] $Directory)
    foreach ($noticeName in $noticeNames) {
        if (Get-ChildItem -LiteralPath $Directory -Recurse -File -Filter $noticeName) { throw "Loose Vernext notice: $noticeName" }
    }
    if ($IsWindows -and (Get-ChildItem -LiteralPath $Directory -Recurse -File -Filter 'Vernext.Directory.Helper*')) {
        throw 'Windows publication unexpectedly contains a loose helper or signature.'
    }
}

function Assert-PublishedHelper {
    param([string] $Directory, [string] $Resources = $Directory)
    if (!$IsWindows) {
        if ((Get-FileHash -LiteralPath (Join-Path $Directory $helperName) -Algorithm SHA256).Hash -cne $helperHash -or
            (Get-FileHash -LiteralPath (Join-Path $Resources "$helperName.sig") -Algorithm SHA256).Hash -cne $signatureHash) {
            throw "Published helper or signature differs from the package: $Directory"
        }
        if ($Resources -ne $Directory -and (Test-Path -LiteralPath (Join-Path $Directory "$helperName.sig"))) {
            throw 'Helper signature must be in Contents/Resources.'
        }
    }
}

$runtimeInfo = [ordered]@{}
$runtimePackVersions = [ordered]@{}
$scenarios = [ordered]@{}
$artifactRoot = Join-Path $runRoot 'build'

function Publish-Probe {
    param([string] $Scenario, [string[]] $Arguments)
    Invoke-DotNet -CommandArguments (@('publish', $probeProject, '-c', 'Release',
        '--artifacts-path', (Join-Path $artifactRoot $Scenario)) + $Arguments + $consumerArguments)
}

function Assert-ProbeRuntime {
    param([string] $Scenario, [string] $Executable, [string[]] $Arguments = @(), [bool] $DynamicCode)
    $json = @(& $Executable @Arguments --runtime-info)
    if ($LASTEXITCODE -ne 0 -or $json.Count -ne 1) { throw "Runtime query failed for $Scenario." }
    $actual = $json[0] | ConvertFrom-Json
    $major = $TargetFramework -replace '^net(\d+)\.0$', '$1'
    if ($actual.targetFramework -cne $TargetFramework -or $actual.frameworkDescription -notmatch "^\.NET $major\." -or
        $actual.isDynamicCodeSupported -isnot [bool] -or $actual.isDynamicCodeSupported -ne $DynamicCode) {
        throw "Unexpected runtime for ${Scenario}: $($json[0])"
    }
    $runtimeInfo[$Scenario] = $actual
}

function Read-RuntimePackVersions {
    param([string] $Scenario)
    $manifest = Join-Path $runRoot "$Scenario-packs.txt"
    $packs = [ordered]@{}
    foreach ($line in Get-Content -LiteralPath $manifest) {
        $name, $version = $line.Split('=', 2)
        if ($name -and ![string]::IsNullOrWhiteSpace($version)) { $packs[$name] = $version }
    }
    $requiredPack = if ($Scenario -eq 'jit') { "Microsoft.NETCore.App.Runtime.$rid" } else { "runtime.$rid.Microsoft.DotNet.ILCompiler" }
    if (!$packs[$requiredPack]) { throw "Missing resolved version for $requiredPack in $manifest." }
    $runtimePackVersions[$Scenario] = $packs
}

function Complete-Scenario {
    param([string] $Scenario, [Diagnostics.Stopwatch] $Elapsed)
    $scenarios[$Scenario] = [ordered]@{ Status = 'passed'; DurationSeconds = [Math]::Round($Elapsed.Elapsed.TotalSeconds, 3) }
}

if (!$reusePackage -and (Get-FileHash -LiteralPath $originalHelper -Algorithm SHA256).Hash -ne $helperHash) {
    throw 'The packaged helper does not match the current helper build.'
}
$packageCache = Join-Path $runRoot 'nuget'
$packageHash = (Get-FileHash -LiteralPath $PackagePath -Algorithm SHA256).Hash
$consumerArguments = @("-p:VernextProbeVersion=$probeVersion", "-p:VernextProbeTargetFramework=$TargetFramework",
    "-p:RestoreAdditionalProjectSources=$packageSource", "-p:RestorePackagesPath=$packageCache", '-warnaserror')
. (Join-Path $PSScriptRoot 'UpgradeVerification.ps1')

# 用缺少 helper 的 RID 发布 AnyCPU 检查入口，再在本机运行；不作为 ARM64 运行证据。
$checkDirectory = Join-Path $runRoot 'check-only'
$checkOnlyRid = 'win-arm64'
$elapsed = [Diagnostics.Stopwatch]::StartNew()
Publish-Probe 'check-only' @(
    '-r', $checkOnlyRid, '--self-contained', 'false',
    '-p:UseAppHost=false', '-p:PlatformTarget=AnyCPU', '-p:PublishAot=false', '-p:PublishSingleFile=false',
    '-o', $checkDirectory
)
$resolvedHash = Get-RestoredVernextPackageHash $packageCache $probeVersion $PackagePath
if (Get-ChildItem -LiteralPath $checkDirectory -Recurse -File -Filter 'Vernext.Directory.Helper*') {
    throw 'The check-only consumer unexpectedly received a helper for another RID.'
}
Invoke-DotNet -CommandArguments @((Join-Path $checkDirectory 'Vernext.PackageProbe.dll'), '--check-only')
Assert-PublishedNotices -Directory $checkDirectory
Complete-Scenario 'check-only' $elapsed

# 普通、不指定 RID 的发布同样验证当前平台的内嵌或外置布局。
$defaultPublishRoot = Join-Path $runRoot 'no-rid'
$defaultDirectory = if ($IsMacOS) { Join-Path $defaultPublishRoot 'Probe.app/Contents/MacOS' } else { $defaultPublishRoot }
$elapsed = [Diagnostics.Stopwatch]::StartNew()
Publish-Probe 'no-rid' @(
    '--self-contained', 'false',
    '-p:PublishAot=false', '-p:PublishSingleFile=false',
    '-o', $defaultDirectory
)
$defaultResources = if ($IsMacOS) { Join-Path $defaultDirectory '../Resources' } else { $defaultDirectory }
Assert-PublishedHelper $defaultDirectory $defaultResources
Assert-PublishedNotices -Directory $defaultPublishRoot
$readText = Join-Path $runRoot 'default-license-text.txt'
Invoke-DotNet -CommandArguments @((Join-Path $defaultDirectory 'Vernext.PackageProbe.dll'), '--licenses', $readText)
if ((Get-FileHash $readText).Hash -ne (Get-FileHash $expectedText).Hash) { throw 'Multi-file notices differ from package originals.' }
Invoke-DotNet -CommandArguments @((Join-Path $defaultDirectory 'Vernext.PackageProbe.dll'), '--verify-default-helper', $referenceDirectory, $helperHash)
Assert-ProbeRuntime -Scenario 'no-rid' -Executable 'dotnet' -Arguments @((Join-Path $defaultDirectory 'Vernext.PackageProbe.dll')) -DynamicCode $true
Complete-Scenario 'no-rid' $elapsed

$modes = @()
foreach ($mode in @('jit', 'aot')) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $publishDirectory = Join-Path $runRoot $mode
    $publishArguments = @(
        '-r', $rid, '--self-contained', 'true',
        "-p:VernextProbePackManifest=$(Join-Path $runRoot "$mode-packs.txt")",
        '-o', $publishDirectory
    )
    if ($mode -eq 'aot') {
        $publishArguments += @('-p:PublishAot=true', '-p:PublishSingleFile=false')
    }
    else {
        $publishArguments += @('-p:PublishAot=false', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
    }
    Publish-Probe $mode $publishArguments
    Read-RuntimePackVersions $mode
    Assert-PublishedHelper $publishDirectory
    if (Test-Path (Join-Path $publishDirectory 'Vernext.PackageProbe.dll')) {
        throw "Unexpected managed entry assembly in the $mode publication."
    }
    if ($mode -eq 'aot' -and (Get-ChildItem -LiteralPath $publishDirectory -Filter '*coreclr*')) {
        throw 'AOT publication unexpectedly contains CoreCLR.'
    }

    $executable = Join-Path $publishDirectory "Vernext.PackageProbe$suffix"
    Assert-ProbeRuntime -Scenario $mode -Executable $executable -DynamicCode ($mode -eq 'jit')
    Assert-PublishedNotices -Directory $publishDirectory
    $readText = Join-Path $runRoot "$mode-license-text.txt"
    & $executable --licenses $readText
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $readText).Hash -ne (Get-FileHash $expectedText).Hash) {
        throw "The $mode executable did not return all packaged notices."
    }
    $probeArguments = @('--self-test', $referenceHelper)
    if ($retainedHelper) { $probeArguments += @($retainedHelper, $unresponsiveHelper) }
    & $executable @probeArguments
    if ($LASTEXITCODE -ne 0) { throw "$mode package verification failed." }
    & $executable --cache-tests (Join-Path $runRoot "$mode-cache")
    if ($LASTEXITCODE -ne 0) { throw "$mode cache and history verification failed." }
    $modes += [ordered]@{ Mode = $mode; Passed = $true; ApplicationBytes = (Get-Item $executable).Length }
    Complete-Scenario $mode $elapsed
}

# 仅引用包而未使用任何 SDK API，AOT 主程序仍须自带同一份完整文本。
$elapsed = [Diagnostics.Stopwatch]::StartNew()
$unusedDirectory = Join-Path $runRoot 'aot-unused'
Publish-Probe 'aot-unused' @('-r', $rid, '--self-contained', 'true',
    '-p:PublishAot=true', '-p:VernextProbeUnreferencedLicenses=true', '-o', $unusedDirectory)
$unusedApp = Join-Path $unusedDirectory "Vernext.PackageProbe$suffix"
& $unusedApp
if ($LASTEXITCODE -ne 0) { throw 'Unreferenced AOT consumer failed to start.' }
$binary = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($unusedApp))
$notices = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($expectedText))
if (!$binary.Contains($notices, [StringComparison]::Ordinal)) { throw 'Unreferenced license text was trimmed from the AOT executable.' }
Complete-Scenario 'aot-unused' $elapsed

if ($CheckOptimizedPublish -and $TargetFramework -eq 'net11.0') {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $optimizedRoot = Join-Path $runRoot 'aot-optimized'
    $optimizedDirectory = if ($IsMacOS) { Join-Path $optimizedRoot 'Probe.app/Contents/MacOS' } else { $optimizedRoot }
    $optimizedResources = if ($IsMacOS) { Join-Path $optimizedDirectory '../Resources' } else { $optimizedDirectory }
    Publish-Probe 'aot-optimized' @('-r', $rid, '--self-contained', 'true', '-p:PublishAot=true',
        '-p:PublishSingleFile=false', '-p:UseOptimizedPublish=true',
        "-p:VernextProbePackManifest=$(Join-Path $runRoot 'aot-optimized-packs.txt')", '-o', $optimizedDirectory)
    Read-RuntimePackVersions 'aot-optimized'
    Assert-PublishedHelper $optimizedDirectory $optimizedResources
    Assert-PublishedNotices $optimizedRoot
    $optimizedApp = Join-Path $optimizedDirectory "Vernext.PackageProbe$suffix"
    Assert-ProbeRuntime -Scenario 'aot-optimized' -Executable $optimizedApp -DynamicCode $false
    & $optimizedApp --verify-helper (Join-Path $runRoot 'optimized-helper-verification') $helperHash
    if ($LASTEXITCODE -ne 0) { throw 'The optimized AOT executable could not prepare with the signed helper.' }
    $readText = Join-Path $runRoot 'aot-optimized-license-text.txt'
    & $optimizedApp --licenses $readText
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $readText).Hash -ne (Get-FileHash $expectedText).Hash) {
        throw 'The optimized AOT executable did not return all packaged notices.'
    }
    Complete-Scenario 'aot-optimized' $elapsed
}
else {
    $status = if ($TargetFramework -eq 'net11.0') { 'skipped' } else { 'notApplicable' }
    $scenarios['aot-optimized'] = [ordered]@{ Status = $status; DurationSeconds = 0 }
}

$report = [ordered]@{
    PackageVersion = $probeVersion
    SourceRevision = (& git -C $repoRoot rev-parse HEAD)
    HasLocalChanges = [bool](& git -C $repoRoot status --porcelain)
    Sdk = (& dotnet --version)
    OS = [Runtime.InteropServices.RuntimeInformation]::OSDescription
    RuntimeIdentifier = $rid
    TargetFramework = $TargetFramework
    CheckOnlyPublishRid = $checkOnlyRid
    PackageRuntimeIdentifiers = $packageRids
    ReusedPackage = $reusePackage
    HelperBytes = $helperBytes
    HelperSha256 = $helperHash
    PackageBytes = (Get-Item $packagePath).Length
    PackageSha256 = $packageHash
    ResolvedPackageSha256 = $resolvedHash
    RuntimePackVersions = $runtimePackVersions
    RuntimeInfo = $runtimeInfo
    Scenarios = $scenarios
    CheckOnlyWithoutHelperPassed = $true
    DefaultPublishHelperPassed = $true
    DotnetHostedUpgradesPassed = $true
    MacBundleResourcesPassed = $IsMacOS
    HelperSignaturesPassed = $true
    CompleteOfflineNoticesPassed = $true
    UnreferencedAotNoticesPassed = $true
    RetainedHelperRecoveryPassed = $true
    DifferentRetainedBinary = (!$reusePackage -and !$IsMacOS)
    UnacknowledgedHandoffStopped = !$reusePackage
    Runs = $modes
}
$reportPath = Join-Path $runRoot 'report.json'
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Output "Both package consumers passed. Helper: $($report.HelperBytes) bytes."
Write-Output "Verification report: $reportPath"
