# 读取进程本身写出的证据，核对编译目标、实际运行时及应用版本。
function Read-UpgradeRuntime {
    param([string] $Path, [string] $TargetFramework, [string] $Version, [string] $Executable)

    $runtime = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
    $major = $TargetFramework -replace '^net(\d+)\.0$', '$1'
    if ($runtime.targetFramework -cne $TargetFramework -or $runtime.frameworkDescription -notmatch "^\.NET $major\." -or
        $runtime.appVersion -cne $Version -or !$runtime.processPath -or $null -eq $runtime.loadedAssemblies) {
        throw "Unexpected runtime evidence in ${Path}: $($runtime | ConvertTo-Json -Compress)"
    }
    $comparison = if ($IsWindows) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }
    if (!(Test-Path -LiteralPath $runtime.processPath -PathType Leaf) -or
        ![string]::Equals((Resolve-Path -LiteralPath $runtime.processPath).Path, (Resolve-Path -LiteralPath $Executable).Path, $comparison)) {
        throw "The process in $Path did not run from $Executable."
    }
    $runtime
}

function Get-UpgradeFileHashes {
    param([string] $Directory)

    $comparer = if ($IsWindows) { [StringComparer]::OrdinalIgnoreCase } else { [StringComparer]::Ordinal }
    $hashes = [Collections.Generic.Dictionary[string, string]]::new($comparer)
    foreach ($path in [IO.Directory]::EnumerateFiles($Directory, '*', [IO.SearchOption]::AllDirectories)) {
        $relative = [IO.Path]::GetRelativePath($Directory, $path).Replace('\', '/')
        $hashes.Add($relative, (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)
    }
    return ,$hashes
}

function Assert-MultiFilePublish {
    param([string] $Directory, [string] $AssemblyName)

    $entry = if ($IsWindows) { "$AssemblyName.exe" } else { $AssemblyName }
    $coreClr = if ($IsWindows) { 'coreclr.dll' } elseif ($IsMacOS) { 'libcoreclr.dylib' } else { 'libcoreclr.so' }
    foreach ($file in @($entry, $coreClr, "$AssemblyName.dll", "$AssemblyName.deps.json", "$AssemblyName.runtimeconfig.json")) {
        if (!(Test-Path -LiteralPath (Join-Path $Directory $file) -PathType Leaf)) {
            throw "Missing self-contained multi-file asset: $Directory/$file"
        }
    }
}

function Assert-UpgradeFiles {
    param(
        [string] $Installation,
        $NewFiles,
        $OldFiles,
        $NewRuntime,
        [hashtable] $PreservedContents = @{},
        [switch] $RemoveOldOnly
    )

    if (!$NewFiles.Count) { throw 'The new publication is empty.' }
    foreach ($relative in $NewFiles.Keys) {
        if ($PreservedContents.ContainsKey($relative)) { continue }
        $path = Join-Path $Installation $relative
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $NewFiles[$relative]) {
            throw "Installed file differs from the new publication: $relative"
        }
    }
    foreach ($relative in $PreservedContents.Keys) {
        if ([IO.File]::ReadAllText((Join-Path $Installation $relative)) -cne $PreservedContents[$relative]) {
            throw "Preserved local file changed: $relative"
        }
    }
    $oldOnly = @()
    $retiredAssemblies = @()
    if ($null -ne $OldFiles) {
        $oldOnly = @($OldFiles.Keys | Where-Object { !$NewFiles.ContainsKey($_) } | Sort-Object)
        foreach ($relative in $oldOnly) {
            if ($PreservedContents.ContainsKey($relative)) { continue }
            $path = Join-Path $Installation $relative
            if ($RemoveOldOnly) {
                if (Test-Path -LiteralPath $path) { throw "Old-only file survived bundle replacement: $relative" }
                continue
            }
            if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $OldFiles[$relative]) {
                throw "Old-only file was modified: $relative"
            }
            if ([IO.Path]::GetExtension($path) -in @('.dll', '.exe')) {
                try { $retiredAssemblies += [Reflection.AssemblyName]::GetAssemblyName($path).Name }
                catch [BadImageFormatException] { } # 原生程序和库没有托管程序集名。
            }
        }
        foreach ($retired in $retiredAssemblies) {
            if ($NewRuntime.loadedAssemblies -contains $retired) {
                throw "The new process loaded an old-only assembly: $retired"
            }
        }
    }
    [ordered]@{
        NewFileCount = $NewFiles.Count
        VerifiedNewFileCount = @($NewFiles.Keys | Where-Object { !$PreservedContents.ContainsKey($_) }).Count
        PreservedLocalPaths = @($PreservedContents.Keys | Sort-Object)
        OldOnlyFiles = $oldOnly
        OldOnlyAssemblies = @($retiredAssemblies | Sort-Object -Unique)
    }
}

function Resolve-VernextPackageSource {
    param([string] $Source, [string] $Version, [string] $RunDirectory)

    if (!$Source -or !(Test-Path -LiteralPath $Source -PathType Container)) {
        return @{ Source = $Source; PackagePath = $null }
    }

    # 按调用目录解析本地源，逐层按名称匹配以支持区分大小写的文件系统。
    $root = (Resolve-Path -LiteralPath $Source).Path
    $normalized = $Version.ToLowerInvariant()
    $fileName = "vernext.$normalized.nupkg"
    $packages = @(Get-ChildItem -LiteralPath $root -File | Where-Object { $_.Name -ieq $fileName })
    if (!$packages.Count) {
        $packages = @(Get-ChildItem -LiteralPath $root -Directory | Where-Object { $_.Name -ieq 'vernext' } |
            ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Directory } | Where-Object { $_.Name -ieq $Version } |
            ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -File } | Where-Object { $_.Name -ieq $fileName })
    }
    if ($packages.Count -ne 1) { throw "Expected one $fileName in local package source $root. Found $($packages.Count)." }

    $package = $packages[0]
    $relative = [IO.Path]::GetRelativePath($root, $package.FullName).Replace('\', '/')
    $canonical = "vernext/$normalized/$fileName"
    if ($RunDirectory -and !$IsWindows -and ($package.Extension -cne '.nupkg' -or
        ($relative.Contains('/') -and $relative -cne $canonical))) {
        # NuGet 在区分大小写的文件系统上按小写查找分层源。用本轮平铺副本还原，仍以原件核对哈希。
        $root = Join-Path $RunDirectory 'candidate-source'
        New-Item -ItemType Directory -Path $root | Out-Null
        Copy-Item -LiteralPath $package.FullName -Destination (Join-Path $root $fileName)
    }
    @{ Source = $root; PackagePath = $package.FullName }
}

function Get-RestoredVernextPackageHash {
    param([string] $PackagesDirectory, [string] $Version, [string] $ExpectedPackage)

    $normalized = $Version.ToLowerInvariant()
    $restored = Join-Path $PackagesDirectory "vernext/$normalized/vernext.$normalized.nupkg"
    $hash = (Get-FileHash -LiteralPath $restored -Algorithm SHA256).Hash
    if ($ExpectedPackage -and (Get-FileHash -LiteralPath $ExpectedPackage -Algorithm SHA256).Hash -cne $hash) {
        throw 'The restored Vernext package differs from the supplied candidate.'
    }
    $hash
}

function Start-UpgradeFeed {
    param([string] $Directory)

    Start-ThreadJob -ArgumentList $Directory -ScriptBlock {
        param($directory)
        $ErrorActionPreference = 'Stop'
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $listener.Start()
        try {
            $portFile = Join-Path $directory 'port.txt'
            [IO.File]::WriteAllText("$portFile.tmp", $listener.LocalEndpoint.Port.ToString())
            [IO.File]::Move("$portFile.tmp", $portFile)
            while ($true) {
                if (!$listener.Pending()) { Start-Sleep -Milliseconds 50; continue }
                $client = $listener.AcceptTcpClient()
                try {
                    $stream = $client.GetStream()
                    $stream.ReadTimeout = 5000
                    $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::ASCII, $false, 1024, $true)
                    try {
                        $request = $reader.ReadLine()
                        while ($reader.ReadLine()) { }
                    }
                    finally { $reader.Dispose() }
                    $name = switch ($request) {
                        'GET /update.json HTTP/1.1' { 'update.json' }
                        'GET /update.zip HTTP/1.1' { 'update.zip' }
                    }
                    if ($name) {
                        $file = [IO.File]::OpenRead((Join-Path $directory $name))
                        try {
                            $header = [Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: $($file.Length)`r`nConnection: close`r`n`r`n")
                            $stream.Write($header)
                            $file.CopyTo($stream)
                        }
                        finally { $file.Dispose() }
                    }
                    else {
                        $stream.Write([Text.Encoding]::ASCII.GetBytes("HTTP/1.1 404 Not Found`r`nContent-Length: 0`r`nConnection: close`r`n`r`n"))
                    }
                }
                catch [IO.IOException] { } # 客户端取消下载时继续服务后续请求。
                finally { $client.Dispose() }
            }
        }
        finally { $listener.Stop() }
    }
}

function Wait-UpgradeFeed {
    param($Job, [string] $Directory)

    $portFile = Join-Path $Directory 'port.txt'
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while (!(Test-Path -LiteralPath $portFile)) {
        if ($Job.State -ne 'Running' -and $Job.State -ne 'NotStarted') {
            Receive-Job $Job | Out-Host
            throw 'The local update source stopped before startup.'
        }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'The local update source did not start.' }
        Start-Sleep -Milliseconds 100
    }
    "http://127.0.0.1:$([IO.File]::ReadAllText($portFile))/update.json"
}
