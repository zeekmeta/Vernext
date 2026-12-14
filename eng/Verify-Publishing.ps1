#requires -Version 7.0
[CmdletBinding()]
param(
    [switch] $Aot,
    [string] $ServerPath = '',
    [string] $OutputRoot = '',
    [Parameter(Mandatory)]
    [string] $PackageVersion,
    [string] $PackageSource = '',
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $OldTfm = 'net8.0',
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $NewTfm = '',
    [switch] $MultiFile
)

# Windows 的真实发布引擎和管理客户端 → Native AOT Server → 指定 NuGet 桌面更新。
# 管理 API 完成隔离服务初始化；发布步骤复用 Publisher，窗口步骤复用 DesktopVerification。
$ErrorActionPreference = 'Stop'
Import-Module Microsoft.PowerShell.Utility
if ($Aot -and $MultiFile) { throw 'Choose either -Aot or -MultiFile.' }
if (!$NewTfm) { $NewTfm = $OldTfm }
. (Join-Path $PSScriptRoot 'UpgradeVerification.ps1')
$publishMode = if ($Aot) { 'Aot' } elseif ($MultiFile) { 'MultiFile' } else { 'SingleFile' }
$publishSingleFile = ($publishMode -eq 'SingleFile').ToString().ToLowerInvariant()
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier -ne 'win-x64') {
    throw 'Publisher end-to-end verification requires Windows x64.'
}
$repoRoot = Split-Path -Parent $PSScriptRoot
if (!$ServerPath) { $ServerPath = Join-Path $repoRoot 'artifacts/products/server/win-x64/Vernext.Server.exe' }
$ServerPath = (Resolve-Path -LiteralPath $ServerPath).Path
$runId = [guid]::NewGuid().ToString('N')
if (!$OutputRoot) { $OutputRoot = Join-Path $repoRoot "artifacts/publishing-verification/$runId" }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if (Test-Path -LiteralPath $OutputRoot) { throw 'Use a new output directory for this isolated verification.' }
New-Item -ItemType Directory -Path $OutputRoot | Out-Null
Write-Output "Publishing verification directory: $OutputRoot"
$sampleDirectory = Join-Path $repoRoot 'samples/Vernext.Avalonia'
$sample = Join-Path $sampleDirectory 'Vernext.Avalonia.csproj'
$candidate = Resolve-VernextPackageSource $PackageSource $PackageVersion $OutputRoot
$PackageSource = $candidate.Source
$tokenPath = Join-Path $OutputRoot 'publish-token.txt'
$keyPath = Join-Path $OutputRoot 'public-key.pem'
$installation = Join-Path $OutputRoot 'app'
$executable = Join-Path $installation 'Vernext.Avalonia.exe'
$serverProcess = $null
$web = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
$script:csrf = ''
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$base = "http://127.0.0.1:$port/"

function Invoke-DotNet([string[]] $CommandArguments) {
    & dotnet @CommandArguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($CommandArguments[0]) failed: $LASTEXITCODE" }
}

function Request([string] $Method, [string] $Path, $Body = $null) {
    $parameters = @{ Uri = [Uri]::new([Uri]$base, $Path); Method = $Method; WebSession = $web; TimeoutSec = 15 }
    if ($script:csrf) { $parameters.Headers = @{ 'X-CSRF-TOKEN' = $script:csrf } }
    if ($null -ne $Body) { $parameters.Body = $Body | ConvertTo-Json -Depth 5; $parameters.ContentType = 'application/json' }
    $response = Invoke-WebRequest @parameters
    if ($response.Content) { return $response.Content | ConvertFrom-Json }
}

try {
    $serverProcess = Start-Process -FilePath $ServerPath -ArgumentList @('--urls', $base, '--data', ('"' + (Join-Path $OutputRoot 'data') + '"')) `
        -WorkingDirectory $OutputRoot -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $OutputRoot 'server.log') -RedirectStandardError (Join-Path $OutputRoot 'server.err')
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($serverProcess.HasExited) { throw "Server exited. Inspect $OutputRoot/server.err" }
        $boot = [string](Get-Content -LiteralPath (Join-Path $OutputRoot 'server.log') -Raw)
        $setup = [regex]::Match($boot, '\?setup=([0-9A-F]{64})').Groups[1].Value
        if ($setup.Length -eq 64 -and $boot.Contains('Press Ctrl+C to stop.')) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'Server did not start within 30 seconds.' }
        Start-Sleep -Milliseconds 100
    } while ($true)
    $script:csrf = (Request GET 'api/session').csrfToken
    Request POST 'api/setup' @{ token = $setup; username = 'publishing-test'; password = "Test-$runId" }
    $script:csrf = (Request GET 'api/session').csrfToken
    $appId = 'avalonia-publishing'
    $app = Request POST 'api/apps' @{ appId = $appId; name = 'Avalonia 发布演练'; channels = @('stable') }
    [IO.File]::WriteAllText($keyPath, $app.publicKeyPem)
    $credential = Request POST "api/apps/$appId/tokens" @{ name = '隔离 Publisher 演练' }
    [IO.File]::WriteAllText($tokenPath, $credential.token)

    $packageCache = Join-Path $OutputRoot 'nuget'
    $packageArguments = @("-p:VernextSampleVersion=$PackageVersion", "-p:RestorePackagesPath=$packageCache")
    if ($PackageSource) { $packageArguments += "-p:RestoreAdditionalProjectSources=$PackageSource" }
    # 旧版独立发布；新版由 Publisher 自己读取配置和发布版本，不能上传预先构建的目录。
    Invoke-DotNet (@('publish', $sample, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '-p:Version=1.0.0', "-p:VernextSampleTargetFramework=$OldTfm",
        "-p:PublishAot=$($Aot.IsPresent.ToString().ToLowerInvariant())",
        "-p:PublishSingleFile=$publishSingleFile", '-warnaserror',
        '--artifacts-path', (Join-Path $OutputRoot 'build/old'), '-o', $installation) + $packageArguments)
    if ($MultiFile) { Assert-MultiFilePublish $installation 'Vernext.Avalonia' }
    [IO.File]::WriteAllText((Join-Path $installation 'settings.txt'), 'original local settings')
    [IO.File]::WriteAllText((Join-Path $installation 'obsolete.txt'), 'remove me')
    New-Item -ItemType Directory -Path (Join-Path $installation 'logs') | Out-Null
    [IO.File]::WriteAllText((Join-Path $installation 'logs/keep.txt'), 'keep log')
    $oldFiles = if ($MultiFile) { Get-UpgradeFileHashes $installation }

    # TargetFramework 由示例项目读取，须在 .csproj 属性求值前设置。
    $newSampleDirectory = Join-Path $OutputRoot 'sample-new'
    New-Item -ItemType Directory -Path $newSampleDirectory | Out-Null
    Get-ChildItem -LiteralPath $sampleDirectory | Where-Object { $_.Name -notin @('bin', 'obj') } |
        Copy-Item -Destination $newSampleDirectory -Recurse
    $newSample = Join-Path $newSampleDirectory 'Vernext.Avalonia.csproj'
    [IO.File]::WriteAllText((Join-Path $newSampleDirectory 'Directory.Build.props'), @"
<Project>
  <Import Project="$([Security.SecurityElement]::Escape((Join-Path $repoRoot 'Directory.Build.props')))" />
  <PropertyGroup>
    <VernextSampleTargetFramework>$NewTfm</VernextSampleTargetFramework>
    <VernextSampleVersion>$([Security.SecurityElement]::Escape($PackageVersion))</VernextSampleVersion>
    <RestorePackagesPath>$([Security.SecurityElement]::Escape($packageCache))</RestorePackagesPath>
    <RestoreAdditionalProjectSources>$([Security.SecurityElement]::Escape($PackageSource))</RestoreAdditionalProjectSources>
  </PropertyGroup>
</Project>
"@)
    $profile = Join-Path $OutputRoot 'Desktop.pubxml'
    [IO.File]::WriteAllText($profile, @"
<Project><PropertyGroup>
  <Version>2.0.0</Version><SelfContained>true</SelfContained>
  <PublishAot>$($Aot.IsPresent.ToString().ToLowerInvariant())</PublishAot>
  <PublishSingleFile>$publishSingleFile</PublishSingleFile>
</PropertyGroup></Project>
"@)
    $probeProject = Join-Path $repoRoot 'publisher/probes/Vernext.PublisherProbe'
    $probeBuild = Join-Path $OutputRoot 'build/publisher'
    Invoke-DotNet @('build', $probeProject, '-c', 'Release', '--artifacts-path', $probeBuild, '-warnaserror')
    $publisherReportPath = Join-Path $OutputRoot 'publisher.json'
    Invoke-DotNet @((Join-Path $probeBuild 'bin/Vernext.PublisherProbe/release/Vernext.PublisherProbe.dll'),
        '--publish', $base, $appId, $tokenPath, $newSample, $profile, $publisherReportPath)
    Remove-Item -LiteralPath $tokenPath
    $publisher = Get-Content -LiteralPath $publisherReportPath -Raw | ConvertFrom-Json
    # PublisherProbe 已用本地归档身份确认发布。再从管理台读取目标，核对发布未改变应用编辑令牌。
    $publishedApp = Request GET "api/apps/$appId"
    $channel = $publishedApp.channels | Where-Object name -CEQ $publisher.Channel
    $target = $channel.targets | Where-Object rid -CEQ $publisher.RuntimeIdentifier
    if ($app.concurrencyStamp -cnotmatch '^[0-9a-f]{64}$' -or $publishedApp.concurrencyStamp -cne $app.concurrencyStamp -or
        $target.releaseId -cne $publisher.ReleaseId -or $target.version -cne $publisher.Version) {
        throw 'The published channel target or application concurrency stamp did not match the Publisher run.'
    }
    if ($MultiFile) { Assert-MultiFilePublish $publisher.BuildDirectory 'Vernext.Avalonia' }
    $newFiles = Get-UpgradeFileHashes $publisher.BuildDirectory
    $resolvedHash = Get-RestoredVernextPackageHash $packageCache $PackageVersion $candidate.PackagePath

    # 地址和公钥由应用的本地启动输入提供，实际检查与下载无需管理员或发布令牌。
    $start = [Diagnostics.ProcessStartInfo]::new($executable)
    $start.UseShellExecute = $false
    foreach ($argument in @('--feed', $base, '--app', $appId, '--public-key', $keyPath, '--data', $installation, '--verify', $OutputRoot)) {
        $start.ArgumentList.Add($argument)
    }
    $application = [Diagnostics.Process]::Start($start)
    try {
        $deadline = [DateTime]::UtcNow.AddMinutes(3)
        while (!(Test-Path -LiteralPath (Join-Path $OutputRoot 'passed.txt'))) {
            if (Test-Path -LiteralPath (Join-Path $OutputRoot 'failed.txt')) { throw [IO.File]::ReadAllText((Join-Path $OutputRoot 'failed.txt')) }
            if ($application.HasExited -and $application.ExitCode -ne 0) { throw "Desktop exited: $($application.ExitCode)" }
            if ([DateTime]::UtcNow -gt $deadline) { throw "Desktop verification timed out. Inspect $OutputRoot" }
            Start-Sleep -Milliseconds 200
        }
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while (@(Get-Process -Name 'Vernext.Avalonia' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $executable }).Count -gt 0) {
            if ([DateTime]::UtcNow -gt $deadline) { throw 'The updated desktop did not exit normally.' }
            Start-Sleep -Milliseconds 100
        }
    } finally { $application.Dispose() }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($executable).FileVersion -ne '2.0.0.0') { throw 'The installed executable has the wrong version.' }
    $oldRuntime = Read-UpgradeRuntime (Join-Path $OutputRoot 'old-runtime.json') $OldTfm '1.0.0' $executable
    $newRuntime = Read-UpgradeRuntime (Join-Path $OutputRoot 'new-runtime.json') $NewTfm '2.0.0' $executable
    $files = Assert-UpgradeFiles $installation $newFiles $oldFiles $newRuntime @{
        'settings.txt' = 'saved after preparation'; 'logs/keep.txt' = 'keep log'
    }
    Request DELETE "api/apps/$appId/tokens/$($credential.id)"
    [ordered]@{
        Passed = $true; CheckedAt = [DateTimeOffset]::UtcNow; SourceRevision = (& git -C $repoRoot rev-parse HEAD)
        HasLocalChanges = [bool](& git -C $repoRoot status --porcelain); RuntimeIdentifier = 'win-x64'
        PackageVersion = $PackageVersion; ResolvedPackageSha256 = $resolvedHash
        OldTargetFramework = $OldTfm; NewTargetFramework = $NewTfm; TargetFramework = $NewTfm
        PublishMode = $publishMode; OldRuntime = $oldRuntime; NewRuntime = $newRuntime; Files = $files
        NativeAot = $Aot.IsPresent; ServerSha256 = (Get-FileHash -LiteralPath $ServerPath).Hash
        Publisher = $publisher; PublisherConfirmationUiVerified = $false
        Result = [IO.File]::ReadAllText((Join-Path $OutputRoot 'passed.txt'))
        CloseVetoPassed = $true; SaveFailurePassed = $true; PreparationCancellationPassed = $true; UpdatedCheckPassed = $true
    } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $OutputRoot 'report.json') -Encoding utf8NoBOM
    Write-Output "Publisher → Server → SDK desktop verification passed: $OutputRoot"
}
finally {
    if (Test-Path -LiteralPath $tokenPath) { Remove-Item -LiteralPath $tokenPath }
    # 只收尾本轮创建的服务和隔离安装目录内的桌面进程。
    Get-Process -Name 'Vernext.Avalonia' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $executable } | Stop-Process -ErrorAction SilentlyContinue
    if ($serverProcess) {
        if (!$serverProcess.HasExited) { Stop-Process -Id $serverProcess.Id; $serverProcess.WaitForExit() }
        $serverProcess.Dispose()
    }
}
