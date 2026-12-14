#requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $SigningKeyPath,
    [ValidateSet('win-x64', 'linux-x64', 'osx-arm64', 'osx-x64')]
    [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [string] $AssetsDirectory,
    [string] $HelperPath
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $AssetsDirectory) { $AssetsDirectory = Join-Path $repoRoot 'artifacts/helper-assets' }
$AssetsDirectory = [IO.Path]::GetFullPath($AssetsDirectory)
$stageRoot = Join-Path $AssetsDirectory "runtimes/$RuntimeIdentifier/native"
$suffix = if ($RuntimeIdentifier.StartsWith('win-')) { '.exe' } else { '' }

$signer = [Security.Cryptography.ECDsa]::Create()
try {
    $signer.ImportFromPem([IO.File]::ReadAllText([IO.Path]::GetFullPath($SigningKeyPath)))
    if ($signer.ExportParameters($false).Curve.Oid.Value -ne '1.2.840.10045.3.1.7') {
        throw 'The helper signing key must use ECDSA P-256.'
    }
    $publicKey = $signer.ExportSubjectPublicKeyInfo()
    $publicKeyPath = Join-Path $AssetsDirectory 'helper-public-key.der'
    if ((Test-Path -LiteralPath $publicKeyPath) -and
        [Convert]::ToHexString([IO.File]::ReadAllBytes($publicKeyPath)) -ne [Convert]::ToHexString($publicKey)) {
        throw 'The asset directory belongs to a different signing key. Use the same release key or a separate directory.'
    }

    # 可接收已完成平台代码签名的二进制；本机构建使用源码中固定的方法调用。
    if (-not $HelperPath) {
        $buildRoot = Join-Path $repoRoot "artifacts/helper-build/$([Guid]::NewGuid().ToString('N'))"
        $build = & (Join-Path $PSScriptRoot 'Build-DirectoryHelper.ps1') -OutputDirectory $buildRoot -RuntimeIdentifier $RuntimeIdentifier
        $HelperPath = $build.HelperPath
    }
    $HelperPath = [IO.Path]::GetFullPath($HelperPath)
    $noticeDirectory = Join-Path $AssetsDirectory 'licenses'
    $notices = @(Get-ChildItem -LiteralPath (Join-Path (Split-Path $HelperPath) 'licenses') -File)
    if (!$notices.Count -or @($notices | Where-Object Length -eq 0).Count) {
        throw 'The helper must be accompanied by its non-empty licenses directory.'
    }
    New-Item -ItemType Directory -Force -Path $noticeDirectory | Out-Null
    foreach ($notice in $notices) {
        Copy-Item -LiteralPath $notice.FullName -Destination $noticeDirectory
    }
    # 生成供应用离线读取的文本，HTML 中折叠的许可正文和链接也随包保留。
    $python = if (Get-Command python3 -ErrorAction SilentlyContinue) { 'python3' } else { 'python' }
    if ($IsWindows -and (Get-Command py -ErrorAction SilentlyContinue)) {
        & py -3 (Join-Path $PSScriptRoot 'Build-LicenseText.py') $AssetsDirectory
    } else {
        & $python (Join-Path $PSScriptRoot 'Build-LicenseText.py') $AssetsDirectory
    }
    if ($LASTEXITCODE -ne 0) { throw 'Cannot generate embedded license text.' }
    $bytes = [IO.File]::ReadAllBytes($HelperPath)
    $signature = $signer.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)
    New-Item -ItemType Directory -Force -Path $stageRoot | Out-Null
    $stagedHelper = Join-Path $stageRoot "Vernext.Directory.Helper$suffix"
    [IO.File]::WriteAllBytes($stagedHelper, $bytes)
    [IO.File]::WriteAllBytes("$stagedHelper.sig", $signature)
    [IO.File]::WriteAllBytes($publicKeyPath, $publicKey)
    if (-not $IsWindows) {
        [IO.File]::SetUnixFileMode($stagedHelper, [IO.UnixFileMode]'UserRead,UserWrite,UserExecute,GroupRead,GroupExecute,OtherRead,OtherExecute')
    }
}
finally { $signer.Dispose() }
Write-Output "Staged $RuntimeIdentifier helper at $stageRoot ($((Get-Item "$stageRoot/Vernext.Directory.Helper$suffix").Length) bytes)."
