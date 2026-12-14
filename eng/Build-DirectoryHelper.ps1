#requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [string] $OutputDirectory,
    [ValidateSet('win-x64', 'linux-x64', 'osx-arm64', 'osx-x64')]
    [string] $RuntimeIdentifier = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier,
    [switch] $Verify
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ($RuntimeIdentifier -ne [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier) {
    throw 'Build the helper on a native host matching the requested RID.'
}
$runRoot = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $runRoot) { throw "Helper output must be a new directory: $runRoot" }
$publish = Join-Path $runRoot 'publish'
$licenses = Join-Path $publish 'licenses'
New-Item -ItemType Directory -Path $licenses -Force | Out-Null
$suffix = if ($IsWindows) { '.exe' } else { '' }
$helper = Join-Path $publish "Vernext.Directory.Helper$suffix"

function Build-RustHelper {
    Push-Location (Join-Path $repoRoot 'sdk/helper-rust')
    try {
        # 在源码目录调用 cargo/rustc，让 rust-toolchain.toml 统一选择工具链。
        $build = Join-Path $runRoot 'build'
        & cargo build --release --locked --target-dir $build | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Rust helper build failed.' }
        if ($Verify) {
            # 默认 cargo test 同时构建安装测试所需的 update-probe example。
            & cargo test --release --locked --target-dir $build 2>&1 |
                Tee-Object -FilePath (Join-Path $runRoot 'installation.log') | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'Rust helper installation checks failed.' }
        }
        Copy-Item -LiteralPath (Join-Path $build "release/vernext-directory-helper$suffix") -Destination $helper
        Copy-Item -Path 'licenses/*' -Destination $licenses
        [pscustomobject]@{ Implementation = 'Rust'; Toolchain = (& rustc --version); HelperPath = $helper; HelperProbePath = '' }
    }
    finally { Pop-Location }
}

function Build-CSharpHelper {
    & dotnet publish (Join-Path $repoRoot 'sdk/helper-csharp/src/Vernext.Directory.Helper.csproj') -c Release -r $RuntimeIdentifier `
        --artifacts-path (Join-Path $runRoot 'build') -o $publish -warnaserror | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'C# helper Native AOT publication failed.' }
    $probe = ''
    if ($Verify) {
        $probeDirectory = Join-Path $runRoot 'probe'
        & dotnet publish (Join-Path $repoRoot 'sdk/probes/Vernext.HelperProbe/Vernext.HelperProbe.csproj') -c Release -r $RuntimeIdentifier `
            --artifacts-path (Join-Path $runRoot 'build') -o $probeDirectory -warnaserror | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Helper probe publication failed.' }
        $probe = Join-Path $probeDirectory "Vernext.HelperProbe$suffix"
        & $probe --verify $helper (Join-Path $runRoot 'installation') 2>&1 |
            Tee-Object -FilePath (Join-Path $runRoot 'installation.log') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'C# helper installation checks failed.' }
    }
    $runtimeVersion = & dotnet msbuild (Join-Path $repoRoot 'sdk/helper-csharp/src/Vernext.Directory.Helper.csproj') -getProperty:RuntimeFrameworkVersion
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read the helper runtime version.' }
    [pscustomobject]@{
        Implementation = 'C#'
        Toolchain = ".NET SDK $(& dotnet --version) / Native AOT $runtimeVersion"
        HelperPath = $helper
        HelperProbePath = $probe
    }
}

# 源码维护者只改此调用为 Build-CSharpHelper；构建、原生测试和许可一起切换。
$result = Build-RustHelper
if ($IsMacOS) {
    # Intel 链接器可能输出未签名的 Mach-O。先形成可装入签名 bundle 的最终文件，再生成 Vernext .sig。
    & codesign --display $result.HelperPath 2>$null
    if ($LASTEXITCODE -ne 0) {
        & codesign --sign - $result.HelperPath
        if ($LASTEXITCODE -ne 0) { throw 'Cannot ad-hoc sign the macOS helper.' }
    }
    & codesign --verify --strict $result.HelperPath
    if ($LASTEXITCODE -ne 0) { throw 'macOS helper code signature verification failed.' }
}
if ($Verify) {
    & (Join-Path $PSScriptRoot 'Verify-ArchiveLimits.ps1') -HelperPath $result.HelperPath -OutputDirectory (Join-Path $runRoot 'archive-limits') | Out-Host
}
$result
