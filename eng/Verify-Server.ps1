#requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Native')]
param(
    [Parameter(ParameterSetName = 'Native')]
    [string] $ServerPath = '',
    [Parameter(ParameterSetName = 'Native')]
    [string] $BaselineServerPath = '',
    [Parameter(Mandatory, ParameterSetName = 'Docker')]
    [string] $DockerImage,
    [string] $OutputRoot = '',
    [string] $PackageVersion = '',
    [string] $PackageSource = ''
)

$ErrorActionPreference = 'Stop'
# 在独立 pwsh 进程中先加载 HTTP cmdlet 所属模块，再使用它定义的会话类型。
Import-Module Microsoft.PowerShell.Utility
$repoRoot = Split-Path -Parent $PSScriptRoot
$runId = [guid]::NewGuid().ToString('N')
if (!$OutputRoot) { $OutputRoot = Join-Path $repoRoot "artifacts/server-verification/$runId" }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
New-Item -ItemType Directory -Path $OutputRoot -Force | Out-Null
$testData = Join-Path $OutputRoot 'data'
$hostRid = [Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier
$os = [Runtime.InteropServices.RuntimeInformation]::OSDescription
if ($BaselineServerPath) {
    $BaselineServerPath = (Resolve-Path -LiteralPath $BaselineServerPath).Path
    $baselineServerSha256 = (Get-FileHash -LiteralPath $BaselineServerPath).Hash
}
if (!$DockerImage) {
    if (!$ServerPath) {
        $serverName = if ($IsWindows) { 'Vernext.Server.exe' } else { 'Vernext.Server' }
        $ServerPath = Join-Path $repoRoot "artifacts/products/server/$hostRid/$serverName"
    }
    $ServerPath = (Resolve-Path -LiteralPath $ServerPath).Path
    $serverSha256 = (Get-FileHash -LiteralPath $ServerPath).Hash
    if ($BaselineServerPath -and $baselineServerSha256 -ceq $serverSha256) {
        throw 'Cross-version verification requires different baseline and candidate Server binaries (identical SHA-256).'
    }
    if ($IsWindows) {
        # 将单文件程序复制到本轮目录，验证默认路径时不访问使用者的数据。
        $portableRoot = Join-Path $OutputRoot 'portable'
        New-Item -ItemType Directory -Path $portableRoot -Force | Out-Null
        Copy-Item -LiteralPath $ServerPath -Destination $portableRoot
        $ServerPath = Join-Path $portableRoot (Split-Path -Leaf $ServerPath)
    }
}
# 只创建本轮私有数据和容器；没有清理既有数据目录或复用生产卷。
$containerName = "vernext-check-$runId"
$volumeName = "vernext-check-$runId"
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$base = "http://127.0.0.1:$port"
$script:serverProcess = $null
$script:started = $false
$script:boot = 0
$script:csrf = ''
$web = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
$checks = [Collections.Generic.List[string]]::new()

# 每轮隔离 SDK 探针输出，避免与统一产品构建或另一验证轮争用 bin/obj。
$probeArtifacts = Join-Path $OutputRoot 'probe'
$sdk = & dotnet --version
if ($LASTEXITCODE -ne 0) { throw 'Could not determine the verification SDK version.' }
$packageArguments = @()
if ($PackageVersion) { $packageArguments += "-p:VernextProbeVersion=$PackageVersion" }
if ($PackageSource) {
    if (Test-Path -LiteralPath $PackageSource -PathType Container) { $PackageSource = (Resolve-Path -LiteralPath $PackageSource).Path }
    $packageArguments += "-p:RestoreAdditionalProjectSources=$PackageSource"
}
& dotnet build (Join-Path $repoRoot 'server/probes/Vernext.ServerProbe') -c Release --artifacts-path $probeArtifacts --nologo -warnaserror @packageArguments
if ($LASTEXITCODE -ne 0) { throw 'SDK probe build failed.' }
$probePath = Join-Path $probeArtifacts 'bin/Vernext.ServerProbe/release/Vernext.ServerProbe.dll'

# 存储探针直接验证当前 Server 源码，独立于下方对所选原生程序或镜像的 HTTP 验收。
$catalogArtifacts = Join-Path $OutputRoot 'catalog-probe'
& dotnet build (Join-Path $repoRoot 'server/probes/Vernext.CatalogProbe') -c Release --artifacts-path $catalogArtifacts --nologo -warnaserror
if ($LASTEXITCODE -ne 0) { throw 'Catalog probe build failed.' }
& dotnet (Join-Path $catalogArtifacts 'bin/Vernext.CatalogProbe/release/Vernext.CatalogProbe.dll') |
    Tee-Object -FilePath (Join-Path $OutputRoot 'catalog-probe.log')
if ($LASTEXITCODE -ne 0) { throw 'Catalog probe failed.' }
$checks.Add('当前 Server 源码通过 WAL 启动预检、版本序差分、派生表重建与写入、并发签名、版本说明摘要和万行查询计划验证')

function Check([bool] $Condition, [string] $Description) {
    if (!$Condition) { throw "Check failed: $Description" }
    $checks.Add($Description)
}

function Invoke-Docker([string[]] $Arguments) {
    $result = & docker @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "Docker failed: $result" }
    return $result
}

function Start-Server([switch] $DefaultDataDirectory, [string] $Executable = $ServerPath, [string] $DataDirectory = $testData) {
    $script:boot++
    if ($DockerImage) {
        Invoke-Docker @('run', '-d', '--name', $containerName, '-p', "127.0.0.1:$($port):8765",
            '-v', "$($volumeName):/data", $DockerImage) | Out-Null
    } else {
        $arguments = @('--urls', $base)
        if (!$DefaultDataDirectory) { $arguments += @('--data', ('"' + $DataDirectory + '"')) }
        $launch = @{
            FilePath = $Executable
            ArgumentList = $arguments
            WorkingDirectory = $OutputRoot
            RedirectStandardOutput = (Join-Path $OutputRoot "server-$script:boot.log")
            RedirectStandardError = (Join-Path $OutputRoot "server-$script:boot.err")
            PassThru = $true
        }
        if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
        $script:serverProcess = Start-Process @launch
    }
    $script:started = $true
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        try {
            $live = Invoke-WebRequest "$base/health/live" -SkipHttpErrorCheck -TimeoutSec 1
            if ($live.StatusCode -eq 200 -and (Server-Log).Contains('Press Ctrl+C to stop.')) { return }
        } catch [System.Net.Http.HttpRequestException] { }
          catch [System.Threading.Tasks.TaskCanceledException] { }
        if (!$DockerImage -and $script:serverProcess.HasExited) {
            throw "Server exited: $(Get-Content -LiteralPath (Join-Path $OutputRoot "server-$script:boot.err") -Raw)"
        }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Server did not become live within 30 seconds.'
}

function Server-Log {
    if ($DockerImage) { return (Invoke-Docker @('logs', $containerName)) -join [Environment]::NewLine }
    return Get-Content -LiteralPath (Join-Path $OutputRoot "server-$script:boot.log") -Raw
}

function Stop-Server([switch] $Gracefully) {
    if (!$script:started) { return }
    if ($DockerImage) {
        Invoke-Docker @('kill', $containerName) | Out-Null
        Invoke-Docker @('rm', $containerName) | Out-Null
    } elseif ($script:serverProcess -and !$script:serverProcess.HasExited) {
        if ($Gracefully) {
            if ($IsWindows) {
                # 在独立进程中向 Server 自有控制台发送 Ctrl+C，避免影响验证脚本所在的控制台。
                $job = Start-Job -ArgumentList $script:serverProcess.Id -ScriptBlock {
                    param([int] $TargetPid)
                    $ErrorActionPreference = 'Stop'
                    Add-Type @'
using System.Runtime.InteropServices;
public static class ServerConsole
{
    [DllImport("kernel32.dll")] public static extern bool FreeConsole();
    [DllImport("kernel32.dll")] public static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] public static extern uint GetConsoleProcessList(int[] processes, uint count);
    [DllImport("kernel32.dll")] public static extern bool SetConsoleCtrlHandler(System.IntPtr handler, bool ignore);
    [DllImport("kernel32.dll")] public static extern bool GenerateConsoleCtrlEvent(uint signal, uint processGroupId);
}
'@
                    [ServerConsole]::FreeConsole() | Out-Null
                    if (![ServerConsole]::AttachConsole($TargetPid)) { throw 'Could not attach to the Server console.' }
                    try {
                        $processes = [int[]]::new(2)
                        if ([ServerConsole]::GetConsoleProcessList($processes, 2) -ne 2 -or
                            $TargetPid -notin $processes -or $PID -notin $processes) {
                            throw 'Expected a dedicated Server console.'
                        }
                        if (![ServerConsole]::SetConsoleCtrlHandler([IntPtr]::Zero, $true) -or
                            ![ServerConsole]::GenerateConsoleCtrlEvent(0, 0)) { throw 'Could not send Ctrl+C to Server.' }
                    } finally { [ServerConsole]::FreeConsole() | Out-Null }
                }
                try {
                    if (!(Wait-Job $job -Timeout 15)) { throw 'Server shutdown signal timed out.' }
                    Receive-Job $job
                } finally {
                    if ($job.State -eq 'Running') { Stop-Job $job }
                    Remove-Job $job
                }
            } else {
                & /bin/kill -TERM $script:serverProcess.Id
                if ($LASTEXITCODE -ne 0) { throw 'Could not send SIGTERM to Server.' }
            }
            if (!$script:serverProcess.WaitForExit(15000) -or $script:serverProcess.ExitCode -ne 0 -or
                !(Server-Log).Contains('Application is shutting down')) {
                throw 'Server did not shut down normally.'
            }
        } else {
            Stop-Process -Id $script:serverProcess.Id
            $script:serverProcess.WaitForExit()
        }
    } elseif ($Gracefully) {
        throw 'Server exited before normal shutdown could be verified.'
    }
    $script:started = $false
}

function Request([string] $Method, [string] $Path, $Body = $null, [int] $Expected = 200,
                 [string] $Bearer = '', [hashtable] $ExtraHeaders = @{}) {
    $headers = @{} + $ExtraHeaders
    if ($Bearer) { $headers.Authorization = "Bearer $Bearer" }
    elseif ($script:csrf) { $headers['X-CSRF-TOKEN'] = $script:csrf }
    $parameters = @{ Uri = [Uri]::new([Uri]"$base/", $Path); Method = $Method; SkipHttpErrorCheck = $true; Headers = $headers; TimeoutSec = 15 }
    # Bearer 检查不能借用管理员 Cookie，避免误测应用作用域。
    if (!$Bearer) { $parameters.WebSession = $web }
    if ($null -ne $Body) {
        if ($Body -is [byte[]]) { $parameters.Body = $Body; $parameters.ContentType = 'application/octet-stream' }
        else { $parameters.Body = $Body | ConvertTo-Json -Depth 8; $parameters.ContentType = 'application/json' }
    }
    $response = Invoke-WebRequest @parameters
    if ([int]$response.StatusCode -ne $Expected) {
        throw "$Method $Path returned $($response.StatusCode), expected $Expected. $($response.Content)"
    }
    return $response
}

function Json([string] $Method, [string] $Path, $Body = $null, [string] $Bearer = '') {
    return (Request $Method $Path $Body 200 $Bearer).Content | ConvertFrom-Json
}

function Verify-ManagementReads([string] $Token, [string] $AppName) {
    $options = @(Json GET '/api/app-options')
    $scoped = @(Json GET '/api/app-options' -Bearer $Token)
    Check (($options.appId -join ',') -ceq 'con,second-app,sqlite-check' -and
        $scoped.Count -eq 1 -and $scoped[0].appId -ceq 'sqlite-check' -and $scoped[0].name -ceq $AppName -and
        (($options[0].PSObject.Properties.Name | Sort-Object) -join ',') -ceq 'appId,name' -and
        (($scoped[0].PSObject.Properties.Name | Sort-Object) -join ',') -ceq 'appId,name') '应用切换只返回标识和名称，按名称排序并隔离发布令牌作用域'
    Request GET '/api/apps/con/releases' -Expected 403 -Bearer $Token | Out-Null
    Request GET '/api/apps/con/release-by-version?version=1.0' -Expected 403 -Bearer $Token | Out-Null

    $list = '/api/apps/con/releases'
    $lookup = '/api/apps/con/release-by-version'
    $empty = Json GET $list
    Check ($empty.totalCount -eq 0 -and $empty.items.Count -eq 0 -and !$empty.hasMore) '空应用返回空摘要页'

    $emptyDraft = Json POST $list @{ version = '10.0'; notes = ''; rids = @('win-x64', 'linux-x64') }
    $emptyNotesPage = Json GET "${list}?offset=0&limit=50"
    Check ($emptyNotesPage.items.Count -eq 1 -and $emptyNotesPage.items[0].id -ceq $emptyDraft.id -and
        $emptyNotesPage.items[0].notesPreview -ceq '') '新建空说明草稿后立即读取列表返回 200 和空说明摘要'
    $expected = @{}
    $expected[$emptyDraft.id] = ''

    $face = [char]::ConvertFromUtf32(0x1F642)
    $prefix = $face * 160
    # 第 160 个码点是 NUL，SQL 的字节上限落在第 162 个码点中间。
    $nulPrefix = ($face * 159) + "`0"
    $longNotes = "$nulPrefix$face$face"
    $cases = @(
        @{ version = '1.0+build.7'; notes = "${prefix}尾`r`n第二行"; preview = "${prefix}…" }
        @{ version = '2.0'; notes = "$prefix`n第二行"; preview = $prefix }
        @{ version = '3.0'; notes = "首行`r第二行"; preview = '首行' }
        @{ version = '4.0'; notes = "`r`n第二行"; preview = '' }
        @{ version = '5.0'; notes = "普通首行`r`n第二行"; preview = '普通首行' }
        @{ version = '6.0'; notes = "abc`0def`n第二行"; preview = "abc`0def" }
        @{ version = '7.0'; notes = $longNotes; preview = "${nulPrefix}…" }
        @{ version = '8.0'; notes = "${prefix}$face$face"; preview = "${prefix}…" }
    )
    foreach ($case in $cases) {
        $draft = Json POST $list @{ version = $case.version; notes = $case.notes; rids = @('win-x64', 'linux-x64') }
        $expected[$draft.id] = $case.preview
    }

    $page = Json GET $list
    Check ($page.offset -eq 0 -and $page.limit -eq 50 -and $page.totalCount -eq $expected.Count -and
        $page.items.Count -eq $expected.Count -and !$page.hasMore) '默认分页从零开始，每页最多 50 个版本'
    foreach ($item in $page.items) {
        Check ($expected.ContainsKey($item.id) -and [string]::Equals($item.notesPreview, $expected[$item.id], [StringComparison]::Ordinal) -and
            ($item.rids -join ',') -ceq 'win-x64,linux-x64' -and
            'notes' -cnotin $item.PSObject.Properties.Name -and 'artifacts' -cnotin $item.PSObject.Properties.Name) "版本 $($item.version) 按码点提取首行，保留 RID 顺序"
    }

    $longDraft = Json GET "${lookup}?version=7.0"
    Check ([string]::Equals($longDraft.notes, $longNotes, [StringComparison]::Ordinal)) '创建长说明后详情保留 NUL 及后续字符'
    $changedNotes = "abc`0def`r`n$prefix"
    $draftPath = "$list/$($longDraft.id)"
    Json PATCH $draftPath @{ version = $longDraft.version; revision = $longDraft.revision; notes = $changedNotes; rids = $longDraft.rids } | Out-Null
    $changedSummary = (Json GET $list).items | Where-Object id -CEQ $longDraft.id
    Check ([string]::Equals((Json GET $draftPath).notes, $changedNotes, [StringComparison]::Ordinal) -and
        [string]::Equals($changedSummary.notesPreview, "abc`0def", [StringComparison]::Ordinal)) '编辑长说明后详情与首行摘要都保留 NUL'

    $first = Json GET "${list}?limit=1"
    $rest = Json GET "${list}?offset=1&limit=200"
    $past = Json GET "${list}?offset=2147483647"
    Check ($first.items.Count -eq 1 -and $first.hasMore -and $first.limit -eq 1 -and
        $rest.offset -eq 1 -and $rest.limit -eq 200 -and !$rest.hasMore -and
        $first.totalCount -eq $expected.Count -and $rest.totalCount -eq $expected.Count -and
        ((@($first.items.id) + @($rest.items.id)) -join ',') -ceq ($page.items.id -join ',') -and
        $past.offset -eq 2147483647 -and $past.totalCount -eq $expected.Count -and $past.items.Count -eq 0 -and
        !$past.hasMore) '分页接受 limit 1 和 200，页序连续，越界页仍返回真实总数'
    foreach ($invalid in @(
        @{ query = 'offset=-1'; code = 'offset_invalid' }
        @{ query = 'limit=0'; code = 'limit_invalid' }
        @{ query = 'limit=201'; code = 'limit_invalid' }
    )) {
        $problem = (Request GET "${list}?$($invalid.query)" -Expected 400).Content | ConvertFrom-Json
        Check ($problem.code -ceq $invalid.code) "拒绝无效分页参数 $($invalid.query)"
    }
    foreach ($path in @("${list}?limit=abc", "${list}?offset=2147483648", $lookup)) {
        $response = Request GET $path -Expected 400
        $problem = $response.Content | ConvertFrom-Json
        Check ($response.Headers.'Content-Type' -match '^application/json\b' -and $problem.status -eq 400 -and
            $problem.code -ceq 'request_invalid' -and $problem.type -ceq 'about:blank' -and
            ![string]::IsNullOrWhiteSpace($problem.title) -and ![string]::IsNullOrWhiteSpace($problem.detail) -and
            ![string]::IsNullOrWhiteSpace($problem.traceId)) "$path 绑定失败返回完整的 400 ApiProblem"
    }
    Request POST $list ([byte[]](1, 2, 3)) -Expected 415 | Out-Null

    $version = [Uri]::EscapeDataString('1.0.0+other')
    $match = Json GET "${lookup}?version=$version"
    Check ($match.id -ceq ($page.items | Where-Object version -CEQ '1.0+build.7').id -and
        $match.version -ceq '1.0+build.7' -and $match.notes -ceq $cases[0].notes -and
        'artifacts' -cin $match.PSObject.Properties.Name) '按版本接受编码后的构建元数据，匹配等价优先级并返回完整详情'
    $missing = (Request GET "${lookup}?version=9.0" -Expected 404).Content | ConvertFrom-Json
    $invalid = (Request GET "${lookup}?version=invalid" -Expected 400).Content | ConvertFrom-Json
    $missingApp = (Request GET '/api/apps/absent-app/release-by-version?version=1.0' -Expected 404).Content | ConvertFrom-Json
    Check ($missing.code -ceq 'release_missing' -and $invalid.code -ceq 'version_invalid' -and
        $missingApp.code -ceq 'app_missing') '按版本查询区分草稿不存在、版本无效与应用不存在'
}

function New-PublishRequest($Release, [bool] $IsForced = $false) {
    return @{
        revision = $Release.revision
        isForced = $IsForced
        expectedArtifacts = @($Release.artifacts | ForEach-Object { @{ rid = $_.rid; sha256 = $_.sha256 } })
    }
}

# 只核对本轮服务自有的数据目录；Docker 与原生产物使用同一物理生命周期断言。
function Artifact-Exists([string] $Id) {
    $relative = "apps/app-sqlite-check/artifacts/$Id.zip"
    if ($DockerImage) {
        & docker exec $containerName test -f "/data/$relative" | Out-Null
        return $LASTEXITCODE -eq 0
    }
    return Test-Path -LiteralPath (Join-Path $testData $relative)
}

# 只改写本轮草稿的实体文件，保留服务端已记录的摘要和长度。
function Set-TestArchive([string] $Id, [byte[]] $Bytes) {
    $relative = "apps/app-sqlite-check/artifacts/$Id.zip"
    if ($DockerImage) {
        $file = Join-Path $OutputRoot 'test-archive.zip'
        [IO.File]::WriteAllBytes($file, $Bytes)
        Invoke-Docker @('cp', $file, "${containerName}:/data/$relative") | Out-Null
    } else {
        [IO.File]::WriteAllBytes((Join-Path $testData $relative), $Bytes)
    }
}

# 在本轮原生服务首次借用应用私钥前验证两种导入失败，恢复原文件后继续正常的签名检查。
function Verify-SigningFailure([string] $ManifestPath) {
    $path = Join-Path $testData 'security/app-sqlite-check.pem'
    $original = [IO.File]::ReadAllBytes($path)
    try {
        foreach ($case in @(
            @{ curve = [Security.Cryptography.ECCurve+NamedCurves]::nistP384; reason = '曲线错误' }
            @{ curve = [Security.Cryptography.ECCurve+NamedCurves]::nistP256; reason = '签名身份不匹配' }
        )) {
            $key = [Security.Cryptography.ECDsa]::Create($case.curve)
            try { [IO.File]::WriteAllText($path, $key.ExportPkcs8PrivateKeyPem()) }
            finally { $key.Dispose() }

            $response = Request GET $ManifestPath -Expected 500
            $problem = $response.Content | ConvertFrom-Json
            Check ($response.Headers.'Content-Type' -match '^application/json\b' -and
                $problem.status -eq 500 -and $problem.code -ceq 'storage_failure' -and
                $problem.type -ceq 'about:blank' -and $problem.title -ceq 'storage_failure' -and
                ![string]::IsNullOrWhiteSpace($problem.detail) -and
                ![string]::IsNullOrWhiteSpace($problem.traceId)) "首次租借私钥时$($case.reason)，返回带 traceId 的 500 storage_failure"
        }
    } finally {
        [IO.File]::WriteAllBytes($path, $original)
    }
}

function Get-DataHashes([string] $Directory) {
    Get-ChildItem -LiteralPath $Directory -File -Recurse -Force | ForEach-Object {
        "$([IO.Path]::GetRelativePath($Directory, $_.FullName)) $((Get-FileHash -LiteralPath $_.FullName).Hash)"
    }
}

function Verify-RejectedStartup([string] $Directory, [string[]] $ExpectedErrors) {
    # 所有损坏场景均使用本轮私有副本。检查拒启前后的业务文件和未完成上传。
    $staging = [IO.Directory]::CreateDirectory((Join-Path $Directory 'staging'))
    [IO.File]::WriteAllText((Join-Path $staging.FullName 'rejected.upload'), 'must survive a rejected startup')
    $files = @{}
    foreach ($subdir in @('apps', 'security', 'staging')) {
        $path = Join-Path $Directory $subdir
        if (Test-Path -LiteralPath $path) {
            foreach ($file in Get-ChildItem -LiteralPath $path -File -Recurse) {
                $files[$file.FullName] = (Get-FileHash -LiteralPath $file.FullName).Hash
            }
        }
    }
    try {
        Start-Server -DataDirectory $Directory
        throw "Server accepted damaged data at $Directory."
    } catch {
        if (!$script:serverProcess.HasExited -or $script:serverProcess.ExitCode -ne 1) { throw }
        $errorLog = [IO.File]::ReadAllText((Join-Path $OutputRoot "server-$script:boot.err"))
        foreach ($message in $ExpectedErrors) {
            if (!$errorLog.Contains($message)) { throw "Expected '$message' on stderr for $Directory. $errorLog" }
        }
    } finally { Stop-Server }
    foreach ($path in $files.Keys) {
        if (!(Test-Path -LiteralPath $path) -or (Get-FileHash -LiteralPath $path).Hash -ne $files[$path]) {
            throw "Rejected startup changed stored data: $path"
        }
    }
}

function Verify-StorageProtection($Active, $Withdrawn) {
    foreach ($subdir in @('apps', 'security')) {
        $copy = Join-Path $OutputRoot "missing-db-$subdir"
        New-Item -ItemType Directory -Path $copy | Out-Null
        Copy-Item -LiteralPath (Join-Path $testData $subdir) -Destination $copy -Recurse
        Verify-RejectedStartup $copy @('vernext.db', 'missing or empty')
        Check (!(Test-Path -LiteralPath (Join-Path $copy 'vernext.db'))) "仅有 $subdir 业务文件且缺库时退出码为 1，保留文件和暂存上传"
    }

    foreach ($release in @($Active, $Withdrawn)) {
        $artifact = $release.artifacts | Where-Object rid -eq 'win-x64'
        $copy = Join-Path $OutputRoot "damaged-$($release.id)"
        if (Test-Path -LiteralPath $copy) { throw "Storage verification requires a fresh directory: $copy" }
        Copy-Item -LiteralPath $testData -Destination $copy -Recurse
        $directory = Join-Path $copy 'apps/app-sqlite-check/artifacts'
        $archive = Join-Path $directory "$($artifact.id).zip"
        [IO.File]::WriteAllText((Join-Path $directory "$([guid]::NewGuid().ToString('N')).zip"), 'must survive')
        if ($release.id -ceq $Active.id) {
            Rename-Item -LiteralPath $archive -NewName "$($artifact.id).missing"
        } else {
            [IO.File]::WriteAllBytes($archive, [byte[]](1, 2, 3, 4))
        }
        Verify-RejectedStartup $copy @('appId=sqlite-check', "releaseId=$($release.id)", 'rid=win-x64', "artifactId=$($artifact.id)")
    }
    $checks.Add('有效发布缺归档、已撤回发布归档长度不符均以退出码 1 拒启，定位损坏记录且保留孤儿归档和暂存上传')

    $copy = Join-Path $OutputRoot 'schema-2'
    if (Test-Path -LiteralPath $copy) { throw "Schema verification requires a fresh directory: $copy" }
    Copy-Item -LiteralPath $testData -Destination $copy -Recurse
    $legacyDatabase = Join-Path $copy 'vernext.db'
    $bytes = [IO.File]::ReadAllBytes($legacyDatabase)
    Check ([BitConverter]::ToString($bytes, 60, 4) -eq '00-00-00-04') '新数据库使用渠道强制发布事实的 schema 4'
    # SQLite 文件头第 60 字节起是四字节大端 user_version，闭库后只改变格式标记。
    # 仅复制主库，排除 apps、security、WAL 等目录证据，验证根据库内对象拒绝建表。
    $zero = New-Item -ItemType Directory -Path (Join-Path $OutputRoot 'schema-0-with-tables')
    $zeroDatabase = Join-Path $zero.FullName 'vernext.db'
    $bytes[63] = 0
    [IO.File]::WriteAllBytes($zeroDatabase, $bytes)
    $hash = (Get-FileHash -LiteralPath $zeroDatabase).Hash
    Verify-RejectedStartup $zero.FullName @('vernext.db', 'user_version 0')
    # 宿主会在创建存储前准备空的 security/sessions 目录。
    Check ((Get-FileHash -LiteralPath $zeroDatabase).Hash -ceq $hash -and
        !(Test-Path -LiteralPath "$zeroDatabase-wal") -and !(Test-Path -LiteralPath "$zeroDatabase-shm") -and
        !(Test-Path (Join-Path $zero.FullName 'apps'))) '零版本主库已有业务表时拒绝初始化，保留原文件且不生成 WAL 和 SHM'

    $bytes[63] = 2
    [IO.File]::WriteAllBytes($legacyDatabase, $bytes)
    $hash = (Get-FileHash -LiteralPath $legacyDatabase).Hash
    Verify-RejectedStartup $copy @('Unsupported Vernext database schema version: 2. Expected 4')
    Check ((Get-FileHash -LiteralPath $legacyDatabase).Hash -ceq $hash) '拒绝旧格式后数据库、归档、私钥与暂存文件字节保持不变'
}

function Login([string] $Username, [string] $Password) {
    $script:web = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
    $script:csrf = (Json GET '/api/session').csrfToken
    Request POST '/api/login' @{ username = $Username; password = $Password } 204 | Out-Null
    $session = Json GET '/api/session'
    $script:csrf = $session.csrfToken
    return $session
}

function Verify-History([byte[]] $Archive, [string] $PublicKey) {
    # 独立应用只包含这批记录。即使中文按原始 UTF-8 输出，七条完整说明也会超过单页字节上限。
    $notes = '中' * 65536
    $versions = @(7..1 | ForEach-Object { "$_.0" })
    foreach ($version in $versions) {
        $draft = Json POST '/api/apps/second-app/releases' @{ version = $version; notes = $notes; rids = @('win-x64') }
        $releasePath = "/api/apps/second-app/releases/$($draft.id)"
        $draft = Json PUT "$releasePath/artifacts/win-x64?revision=$($draft.revision)&fileName=app.zip&format=zip" $Archive
        Json PUT "$releasePath/publications/stable" (New-PublishRequest $draft) | Out-Null
    }

    $offset = 0
    $pages = 0
    do {
        $response = Request GET "/api/updates/second-app/stable/win-x64/history?offset=$offset"
        $page = $response.Content | ConvertFrom-Json
        $pages++
        if ($response.RawContentLength -gt 900 * 1024 -or $page.items.Count -notin 1..10) {
            throw "History page at offset $offset exceeded a limit or did not advance."
        }
        foreach ($item in $page.items) {
            if ($offset -ge $versions.Count -or $item.version -cne $versions[$offset] -or $item.notes -cne $notes) {
                throw "Unexpected history version or notes at offset $offset."
            }
            $offset++
        }
        if ($null -ne $page.nextOffset -and ($page.nextOffset -ne $offset -or $offset -ge $versions.Count)) {
            throw "History pagination did not continue at offset $offset."
        }
    } while ($null -ne $page.nextOffset)
    Check ($pages -gt 1 -and $offset -eq $versions.Count) '长中文说明按完整响应的 900 KiB 上限分页，偏移连续且版本、说明完整'

    $keyPath = Join-Path $OutputRoot 'history-public-key.pem'
    [IO.File]::WriteAllText($keyPath, $PublicKey)
    & dotnet $probePath $base second-app stable win-x64 $keyPath ($versions -join ',')
    Check ($LASTEXITCODE -eq 0) 'SDK 使用 GetHistoryAsync 按服务返回的偏移读取全部长说明版本'
}

function Verify-Schema4Upgrade([byte[]] $Archive, [string] $ArchiveSha256) {
    $baselineData = Join-Path $OutputRoot 'baseline-data'
    $backup = Join-Path $OutputRoot 'baseline-backup'
    $upgradeData = Join-Path $OutputRoot 'upgrade-data'
    $rollbackData = Join-Path $OutputRoot 'rollback-data'
    foreach ($directory in @($baselineData, $backup, $upgradeData, $rollbackData)) {
        if (Test-Path -LiteralPath $directory) { throw "Schema 4 verification requires a fresh directory: $directory" }
    }

    $appId = 'schema-four'
    $appPath = "/api/apps/$appId"
    $manifestPath = "/api/updates/$appId/stable/win-x64"
    $username = 'baseline-admin'
    $password = "Baseline-$runId"
    $startCount = $checks.Count
    $script:web = [Microsoft.PowerShell.Commands.WebRequestSession]::new()
    $script:csrf = ''
    Start-Server -Executable $BaselineServerPath -DataDirectory $baselineData
    $setup = [regex]::Match((Server-Log), '\?setup=([0-9A-F]{64})').Groups[1].Value
    $script:csrf = (Json GET '/api/session').csrfToken
    Request POST '/api/setup' @{ token = $setup; username = $username; password = $password } 204 | Out-Null
    $script:csrf = (Json GET '/api/session').csrfToken
    $baselineVersion = (Json GET '/api/system').version
    Check (![string]::IsNullOrWhiteSpace($baselineVersion) -and ![string]::IsNullOrWhiteSpace($serverVersion) -and
        [version]$baselineVersion -lt [version]$serverVersion) "跨版本验收要求基线版本（$baselineVersion）低于候选版本（$serverVersion）"
    $app = Json POST '/api/apps' @{ appId = $appId; name = 'Schema 4 验证'; channels = @('stable') }
    Json POST '/api/apps' @{ appId = 'unrelated'; name = '令牌作用域验证'; channels = @('stable') } | Out-Null
    $credential = Json POST "$appPath/tokens" @{ name = '跨版本发布令牌' }
    $draft = Json POST "$appPath/releases" @{ version = '2.0'; notes = 'Schema 4 发布'; rids = @('win-x64') } $credential.token
    $releasePath = "$appPath/releases/$($draft.id)"
    $draft = Json PUT "$releasePath/artifacts/win-x64?revision=$($draft.revision)&fileName=app.zip&format=zip" $Archive $credential.token
    # schema 4 各版本共用存储。根据本次基线返回的应用模型选择它实际支持的发布请求。
    $publish = if ($app.PSObject.Properties['concurrencyStamp']) { New-PublishRequest $draft $true }
        else { @{ revision = $draft.revision; isForced = $true } }
    $release = Json PUT "$releasePath/publications/stable" $publish $credential.token
    Check ($release.sealed -and $release.artifacts.Count -eq 1) '旧服务使用发布令牌上传并发布到 stable'
    $payload = (Json GET $manifestPath).payload
    $publicKeyPath = Join-Path $OutputRoot 'baseline-public-key.pem'
    [IO.File]::WriteAllText($publicKeyPath, $app.publicKeyPem)

    function Verify-Release([string] $Phase) {
        $manifest = Json GET $manifestPath
        Check ($manifest.payload -ceq $payload) "$Phase 签名清单正文与旧服务发布时完全一致"
        & dotnet $probePath $base $appId stable win-x64 $publicKeyPath
        Check ($LASTEXITCODE -eq 0) "$Phase 使用原公钥通过 SDK 验签并下载归档"
        $body = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($manifest.payload)) | ConvertFrom-Json
        $downloadUri = [Uri]::new([Uri]("$base$manifestPath"), $body.latest.artifact.url)
        $stream = (Request GET $downloadUri.AbsoluteUri).RawContentStream
        try { $downloaded = (Get-FileHash -InputStream $stream).Hash }
        finally { $stream.Dispose() }
        Check ($downloaded -eq $ArchiveSha256) "$Phase 下载归档 SHA-256 与旧服务上传文件一致"
    }

    Verify-Release '旧库'
    Stop-Server -Gracefully
    $database = [IO.File]::ReadAllBytes((Join-Path $baselineData 'vernext.db'))
    Check ([BitConverter]::ToString($database, 60, 4) -eq '00-00-00-04') '旧服务正常停服并确认真实数据库为 schema 4'
    Copy-Item -LiteralPath $baselineData -Destination $backup -Recurse -Force
    $backupHashes = @(Get-DataHashes $backup)
    Check (!(Compare-Object @(Get-DataHashes $baselineData) $backupHashes -CaseSensitive)) '完整备份与停服后的旧数据目录文件一致'
    $baselineCount = $checks.Count - $startCount

    $startCount = $checks.Count
    Copy-Item -LiteralPath $backup -Destination $upgradeData -Recurse -Force
    $directory = Join-Path $upgradeData "apps/app-$appId/artifacts"
    $orphanPath = Join-Path $directory "$([guid]::NewGuid().ToString('N')).zip"
    [IO.File]::WriteAllBytes($orphanPath, $Archive)
    Start-Server -DataDirectory $upgradeData
    $upgradeLog = Server-Log
    Check ($upgradeLog.Contains('Administrator: initialized') -and !$upgradeLog.Contains('?setup=')) '新服务打开原 schema 4 库时无需重新初始化'
    Request GET '/health/ready' | Out-Null
    $carried = Json GET '/api/session'
    Check ($carried.initialized -and $carried.authenticated -and $carried.username -ceq $username) '旧服务签发的管理员 Cookie 可以直接在新服务使用'
    $login = Login $username $password
    Check ($login.authenticated -and $login.username -ceq $username) '原管理员凭据可以在新服务重新登录'
    $system = Json GET '/api/system'
    Check ($system.version -ceq $serverVersion -and $system.dataDirectory -eq $upgradeData) "管理员可访问升级副本上的服务 $serverVersion"
    $allowed = @(Json GET '/api/apps' -Bearer $credential.token)
    Request GET '/api/apps/unrelated' -Bearer $credential.token -Expected 403 | Out-Null
    Check ($allowed.Count -eq 1 -and $allowed[0].appId -ceq $appId -and
        (Json GET $releasePath -Bearer $credential.token).sealed) '原发布令牌仍能读取发布且仅限所属应用'
    Check ((Json GET $appPath).publicKeyPem -ceq $app.publicKeyPem) '升级保留应用签名公钥'
    Verify-Release '前滚后'
    Check (!(Test-Path -LiteralPath $orphanPath) -and
        (Test-Path -LiteralPath (Join-Path $directory "$($release.artifacts[0].id).zip"))) '新服务启动后回收孤儿归档并保留已发布归档'
    Stop-Server -Gracefully
    Start-Server -DataDirectory $upgradeData
    Check ((Json GET '/api/session').authenticated -and (Json GET $appPath).publicKeyPem -ceq $app.publicKeyPem -and
        (Json GET $releasePath -Bearer $credential.token).sealed) '新服务重启后保留会话、应用公钥和发布令牌'
    Verify-Release '新服务重启后'
    Stop-Server -Gracefully
    $upgradeCount = $checks.Count - $startCount

    $startCount = $checks.Count
    Copy-Item -LiteralPath $backup -Destination $rollbackData -Recurse -Force
    Start-Server -Executable $BaselineServerPath -DataDirectory $rollbackData
    Request GET '/health/live' | Out-Null
    Request GET '/health/ready' | Out-Null
    $login = Login $username $password
    Check ($login.authenticated -and $login.username -ceq $username -and
        (Json GET '/api/system').version -ceq $baselineVersion) '恢复备份后基线服务健康检查和管理员登录通过'
    Verify-Release '回退后'
    Stop-Server -Gracefully
    Check (!(Compare-Object $backupHashes @(Get-DataHashes $backup) -CaseSensitive)) '前滚与回退全程保持备份文件字节不变'
    $script:schema4Checks = [ordered]@{ baseline = $baselineCount; upgrade = $upgradeCount; rollback = $checks.Count - $startCount }
    $script:baselineVersion = $baselineVersion
}

try {
    if (!$DockerImage -and $IsWindows) {
        Start-Server -DefaultDataDirectory
        $defaultData = Join-Path (Split-Path -Parent $ServerPath) 'data'
        Check ((Server-Log).Contains("Data directory: $defaultData") -and (Test-Path (Join-Path $defaultData 'vernext.db'))) 'Windows 默认在 EXE 同级 data 创建 SQLite'
        Check (!(Test-Path $testData)) '从其他工作目录启动不改变 Windows 默认数据位置'
        Stop-Server
    }
    Start-Server
    if ($DockerImage) {
        $imagePlatform = (Invoke-Docker @('image', 'inspect', '--format', '{{.Os}}/{{.Architecture}}', $DockerImage) | Select-Object -First 1).Trim()
        $os = (Invoke-Docker @('exec', $containerName, 'uname', '-srm') | Select-Object -First 1).Trim()
        $serverSha256 = ((Invoke-Docker @('exec', $containerName, 'sha256sum', '/app/Vernext.Server') | Select-Object -First 1) -split '\s+')[0].ToUpperInvariant()
    }
    $firstLog = Server-Log
    $expectedData = if ($DockerImage) { '/data' } else { $testData }
    Check ($firstLog.Contains("Data directory: $expectedData")) '显式数据目录优先于平台默认值'
    $firstLog | Set-Content -LiteralPath (Join-Path $OutputRoot 'startup.log') -Encoding utf8
    $setup = [regex]::Match($firstLog, '\?setup=([0-9A-F]{64})').Groups[1].Value
    Check ($setup.Length -eq 64 -and $firstLog.Contains('Storage: SQLite metadata + archive files')) '启动摘要显示 SQLite 和一次性初始化入口'
    Request GET '/health/ready' -Expected 503 | Out-Null
    $html = Request GET '/'
    $asset = [regex]::Match($html.Content, 'src="([^"]+\.js)"').Groups[1].Value
    Check ([bool]$asset) '管理台 HTML 内嵌资源可读取'
    Request GET $asset | Out-Null
    $session = Json GET '/api/session'
    $script:csrf = $session.csrfToken
    $password = "Test-$runId"
    Request POST '/api/setup' @{ token = $setup; username = 'test-admin'; password = $password } 204 | Out-Null
    $session = Json GET '/api/session'
    $script:csrf = $session.csrfToken
    Check ($session.initialized -and $session.authenticated) '管理员初始化和 Cookie 会话有效'
    $serverVersion = (Json GET '/api/system').version
    Request POST '/api/setup' @{ token = $setup; username = 'test-admin'; password = $password } 409 | Out-Null
    Request GET '/health/ready' | Out-Null

    $app = Json POST '/api/apps' @{ appId = 'sqlite-check'; name = 'SQLite 验证'; channels = @('stable', 'preview') }
    $editApp = @{ name = '新名称'; channels = @('preview', 'stable'); concurrencyStamp = $app.concurrencyStamp }
    $savedApp = Json PATCH '/api/apps/sqlite-check' $editApp
    $editApp.name = '旧界面覆盖'
    $conflict = Request PATCH '/api/apps/sqlite-check' $editApp 409
    Check ($app.concurrencyStamp -cmatch '^[0-9a-f]{64}$' -and $savedApp.concurrencyStamp -cne $app.concurrencyStamp -and
        ($conflict.Content | ConvertFrom-Json).code -ceq 'app_changed' -and (Json GET '/api/apps/sqlite-check').name -ceq $savedApp.name) '应用编辑使用并发令牌，旧令牌返回 409 app_changed 并保留已保存内容'
    $second = Json POST '/api/apps' @{ appId = 'second-app'; name = '另一应用'; channels = @('stable') }
    foreach ($invalid in @('Sqlite-check', 'sqlite_check', 'sqlite.check')) {
        Request POST '/api/apps' @{ appId = $invalid; name = '无效标识'; channels = @('stable') } 400 | Out-Null
    }
    $reserved = Json POST '/api/apps' @{ appId = 'con'; name = 'Windows 路径前缀验证'; channels = @('stable') }
    Check ($app.publicKeyPem -ne $second.publicKeyPem -and $reserved.publicKeyPem -ne $app.publicKeyPem) '规范化应用标识与带前缀存储保证独立签名身份'
    $credential = Json POST '/api/apps/sqlite-check/tokens' @{ name = '测试发布者' }
    Check (($credential.token.Length -eq 64) -and ((Json GET '/api/apps' -Bearer $credential.token).Count -eq 1)) '发布令牌仅授权所属应用'
    Request GET '/api/apps/second-app' -Bearer $credential.token -Expected 403 | Out-Null
    Verify-ManagementReads $credential.token $savedApp.name

    $draft = Json POST '/api/apps/sqlite-check/releases' @{ version = '2.0'; notes = '验证中文说明'; rids = @('win-x64', 'linux-x64') } $credential.token
    Request POST '/api/apps/sqlite-check/releases' @{ version = '2.0.0'; notes = ''; rids = @('win-x64') } 409 $credential.token | Out-Null
    $path = "/api/apps/sqlite-check/releases/$($draft.id)"
    # 同一修订同时编辑；使用真实 HTTP 请求检验事务串行化和修订冲突。
    $client = [Net.Http.HttpClient]::new()
    try {
        $client.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $credential.token)
        $edit = @{ revision = 1; version = '2.0'; notes = '并发编辑后'; rids = @('win-x64', 'linux-x64') } | ConvertTo-Json
        $requests = @()
        foreach ($index in 1..2) {
            $message = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Patch, "$base$path")
            $message.Content = [Net.Http.StringContent]::new($edit, [Text.Encoding]::UTF8, 'application/json')
            $requests += $client.SendAsync($message)
        }
        $statuses = @($requests | ForEach-Object { [int]$_.GetAwaiter().GetResult().StatusCode }) | Sort-Object
        Check (($statuses -join ',') -eq '200,409') '两个入口同时修改草稿时仅一个成功'
    } finally { $client.Dispose() }
    $draft = Json GET $path
    $incomplete = Request PUT "$path/publications/stable" @{
        revision = $draft.revision; isForced = $false; expectedArtifacts = @(@{ rid = 'win-x64'; sha256 = '0' * 64 })
    } 409 $credential.token
    Check (($incomplete.Content | ConvertFrom-Json).code -ceq 'artifacts_incomplete') '计划中的归档尚未上传时拒绝发布'

    $archivePath = Join-Path $OutputRoot 'package.zip'
    $zip = [IO.Compression.ZipFile]::Open($archivePath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $writer = [IO.StreamWriter]::new($zip.CreateEntry('app.txt').Open())
        $writer.Write('Vernext SQLite native verification')
        $writer.Dispose()
    } finally { $zip.Dispose() }
    [byte[]]$archive = [IO.File]::ReadAllBytes($archivePath)
    Request PUT "$path/artifacts/win-x64?revision=$($draft.revision)&fileName=invalid.zip&format=zip" ([byte[]](1, 2, 3, 4)) 400 $credential.token | Out-Null
    foreach ($artifactRid in @('win-x64', 'linux-x64')) {
        $draft = Json PUT "$path/artifacts/$($artifactRid)?revision=$($draft.revision)&fileName=app.zip&format=zip" $archive $credential.token
    }
    $oldWindows = ($draft.artifacts | Where-Object rid -eq 'win-x64').id
    $draft = Json PUT "$path/artifacts/win-x64?revision=$($draft.revision)&fileName=app.zip&format=zip" $archive $credential.token
    Check (!(Artifact-Exists $oldWindows) -and (Artifact-Exists ($draft.artifacts | Where-Object rid -eq 'win-x64').id)) '替换草稿归档后回收旧文件并保留新文件'
    $savedArtifactIds = ($draft.artifacts.id | Sort-Object) -join ','
    $draft = Json PATCH $path @{ revision = $draft.revision; version = '2.0'; notes = '更新说明已修改'; rids = @('win-x64', 'linux-x64') } $credential.token
    Check ((($draft.artifacts.id | Sort-Object) -join ',') -eq $savedArtifactIds) '编辑草稿保留仍属于目标平台的归档引用'
    $oldLinux = ($draft.artifacts | Where-Object rid -eq 'linux-x64').id
    $draft = Json PATCH $path @{ revision = $draft.revision; version = '2.0'; notes = '更新说明已修改'; rids = @('win-x64') } $credential.token
    Check ($draft.artifacts.Count -eq 1 -and $draft.artifacts[0].rid -eq 'win-x64') '移除平台只删除对应草稿归档引用'
    Check (!(Artifact-Exists $oldLinux)) '移除平台后回收对应实体归档'
    $draft = Json PATCH $path @{ revision = $draft.revision; version = '2.0'; notes = '更新说明已修改'; rids = @('win-x64', 'linux-x64') } $credential.token
    $draft = Json PUT "$path/artifacts/linux-x64?revision=$($draft.revision)&fileName=app.zip&format=zip" $archive $credential.token
    $obsolete = $draft.revision - 1
    Request PATCH $path @{ revision = $obsolete; version = '2.0'; notes = ''; rids = @('win-x64') } 409 $credential.token | Out-Null
    Request PUT "$path/publications/stable" @{ revision = $draft.revision; isForced = $true } 400 $credential.token | Out-Null
    $duplicate = New-PublishRequest $draft
    $duplicate.expectedArtifacts[1].rid = $duplicate.expectedArtifacts[0].rid
    Request PUT "$path/publications/stable" $duplicate 400 $credential.token | Out-Null
    $mismatch = New-PublishRequest $draft $true
    $mismatch.expectedArtifacts[0].sha256 = '0' * 64
    $conflict = Request PUT "$path/publications/stable" $mismatch 409 $credential.token
    Check (($conflict.Content | ConvertFrom-Json).code -ceq 'artifact_changed') '发布缺少归档清单、重复 RID 返回 400，摘要不匹配返回 409 artifact_changed'
    $publish = New-PublishRequest $draft $true
    $wideRevision = New-PublishRequest $draft $true
    $wideRevision.revision = 2147483648L
    $conflict = Request PUT "$path/publications/stable" $wideRevision 409 $credential.token
    Check (($conflict.Content | ConvertFrom-Json).code -ceq 'draft_changed') '发布接受 64 位修订号并按业务冲突返回 409'

    $damaged = $draft.artifacts[1].id
    [byte[]]$changedBytes = $archive.Clone()
    $changedBytes[-1] = $changedBytes[-1] -bxor 1
    try {
        Set-TestArchive $damaged $changedBytes
        $conflict = Request PUT "$path/publications/stable" $publish 409 $credential.token
        $retained = Json GET $path -Bearer $credential.token
        Check (($conflict.Content | ConvertFrom-Json).code -ceq 'artifact_changed' -and !$retained.sealed -and
            $retained.revision -eq $draft.revision -and $retained.publications.Count -eq 0) '首次封存前拒绝等长损坏归档，草稿修订号不变且未创建发布'
    } finally {
        Set-TestArchive $damaged $archive
    }
    $published = Json PUT "$path/publications/stable" $publish $credential.token
    $conflict = Request PUT "$path/publications/stable/forced" @{ revision = 2147483648L; isForced = $false } 409 $credential.token
    Check (($conflict.Content | ConvertFrom-Json).code -ceq 'draft_changed') '调整强制状态接受 64 位修订号并按业务冲突返回 409'
    $stale = Request PUT "$path/publications/stable" $publish 409 $credential.token
    $mismatch.revision = $published.revision
    $conflict = Request PUT "$path/publications/stable" $mismatch 409 $credential.token
    $repeated = Json PUT "$path/publications/stable" (New-PublishRequest $published $true) $credential.token
    Check (($stale.Content | ConvertFrom-Json).code -ceq 'draft_changed' -and
        ($conflict.Content | ConvertFrom-Json).code -ceq 'artifact_changed' -and $repeated.revision -eq $published.revision) '重复发布先检查修订号和摘要，完全一致才幂等返回'
    Json PUT "$path/publications/preview" (New-PublishRequest $published) $credential.token | Out-Null
    Request PUT "$path/artifacts/win-x64?revision=$($published.revision)&fileName=app.zip&format=zip" $archive 409 $credential.token | Out-Null
    Check ($published.sealed -and $published.artifacts.Count -eq 2) '多平台发布成功且内容被冻结'
    $manifestPath = '/api/updates/sqlite-check/stable/win-x64'
    if (!$DockerImage) { Verify-SigningFailure $manifestPath }
    $manifestBefore = (Json GET $manifestPath).payload
    Request GET '/api/updates/sqlite-check/stable/linux-x64' | Out-Null
    $artifactId = ($published.artifacts | Where-Object rid -eq 'win-x64').id
    $manifest = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($manifestBefore)) | ConvertFrom-Json
    $artifactFields = ($manifest.latest.artifact.PSObject.Properties.Name | Sort-Object) -join ','
    Check ($artifactFields -ceq 'sha256,size,url' -and 'releaseId' -cnotin $manifest.latest.PSObject.Properties.Name) '客户端签名正文只公开 URL、长度和摘要作为归档数据'
    $prefixedManifest = [Uri]"$base/vernext$manifestPath"
    $prefixedArtifact = [Uri]"$base/vernext/api/artifacts/$artifactId"
    Check ([Uri]::new($prefixedManifest, $manifest.latest.artifact.url) -eq $prefixedArtifact) '相对归档 URL 保留外部服务路径前缀'
    $slashEnvelope = Json GET "$manifestPath/"
    $slashManifest = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($slashEnvelope.payload)) | ConvertFrom-Json
    Check ([Uri]::new([Uri]($prefixedManifest.AbsoluteUri + '/'), $slashManifest.latest.artifact.url) -eq $prefixedArtifact) '带尾斜杠的清单也解析到同一归档'
    $range = Request GET "/api/artifacts/$artifactId" -Expected 206 -ExtraHeaders @{ Range = 'bytes=0-3' }
    Check ($range.RawContentLength -eq 4) '已发布归档支持 Range 下载'
    $web.Headers.Remove('Range') | Out-Null

    # 模拟文件已移动、数据库尚未提交时中断的残留；未知文件不属于归档回收范围。
    $orphan = [guid]::NewGuid().ToString('N')
    $directory = 'apps/app-sqlite-check/artifacts'
    if ($DockerImage) {
        Invoke-Docker @('exec', $containerName, 'touch', "/data/$directory/$orphan.zip", "/data/$directory/operator-note.txt") | Out-Null
    } else {
        [IO.File]::WriteAllBytes((Join-Path $testData "$directory/$orphan.zip"), $archive)
        [IO.File]::WriteAllText((Join-Path $testData "$directory/operator-note.txt"), 'retain unknown file')
    }
    Stop-Server
    Start-Server
    Check (!(Artifact-Exists $orphan) -and (Artifact-Exists $artifactId)) '启动回收孤儿归档，同时保留已发布实体'
    if ($DockerImage) { Invoke-Docker @('exec', $containerName, 'test', '-f', "/data/$directory/operator-note.txt") | Out-Null }
    else { Check (Test-Path -LiteralPath (Join-Path $testData "$directory/operator-note.txt")) '启动回收保留未知文件' }
    $restartLog = Server-Log
    Check ($restartLog.Contains('Administrator: initialized') -and !$restartLog.Contains('?setup=')) '中断进程后复用数据恢复管理员，不重新开放初始化'
    $session = Json GET '/api/session'
    $script:csrf = $session.csrfToken
    Check $session.authenticated '重启保留会话保护材料'
    $restored = Json GET '/api/apps/sqlite-check'
    Check ($restored.publicKeyPem -eq $app.publicKeyPem) '重启保持应用签名公钥身份'
    Check ($restored.concurrencyStamp -ceq $savedApp.concurrencyStamp) '草稿、发布及重启不改变应用编辑令牌'
    Check ((Json GET '/api/updates/sqlite-check/stable/win-x64').payload -ceq $manifestBefore) '重启按相同发布事实重新生成清单正文'
    Check ((Json GET "$path" -Bearer $credential.token).sealed) '重启恢复版本和发布令牌'

    $publicKeyPath = Join-Path $OutputRoot 'public-key.pem'
    [IO.File]::WriteAllText($publicKeyPath, $app.publicKeyPem)
    & dotnet $probePath $base sqlite-check stable win-x64 $publicKeyPath
    if ($LASTEXITCODE -ne 0) { throw 'Public SDK manifest or archive verification failed.' }
    $checks.Add('公开 SDK 通过标准服务和显式清单入口验签、下载同一归档并核对摘要')
    & dotnet $probePath $base sqlite-check stable win-x64 $publicKeyPath --parallel-check
    Check ($LASTEXITCODE -eq 0) '最多 32 并发请求实际服务，512 份更新清单均通过 SDK 验签和内容比对'
    function Verify-Check([string] $Current, [string] $Latest, [string] $Minimum, [bool] $Required, [string] $Channel = 'stable', [string] $Rid = 'win-x64') {
        & dotnet $probePath $base sqlite-check $Channel $Rid $publicKeyPath $Current $Latest $Minimum $Required.ToString()
        if ($LASTEXITCODE -ne 0) { throw 'Signed forced-update verification failed.' }
    }
    Verify-Check '1.0.0' '2.0' '2.0' $true
    Verify-Check '1.0.0' '2.0' '-' $false 'preview'
    $next = Json POST '/api/apps/sqlite-check/releases' @{ version = '3.0'; notes = '普通新版'; rids = @('win-x64') }
    $nextPath = "/api/apps/sqlite-check/releases/$($next.id)"
    $next = Json PUT "$nextPath/artifacts/win-x64?revision=$($next.revision)&fileName=app.zip&format=zip" $archive
    $next = Json PUT "$nextPath/publications/stable" (New-PublishRequest $next)
    Verify-Check '1.0.0' '3.0' '2.0' $true
    Verify-Check '2.0' '3.0' '2.0' $false
    Verify-Check '1.0.0' '2.0' '2.0' $true 'stable' 'linux-x64'
    $impact = Json GET "$nextPath/publication-impact"
    $windows = $impact | Where-Object { $_.channel -eq 'stable' -and $_.rid -eq 'win-x64' }
    Check ($windows.optionalMinimumVersion -eq '2.0' -and $windows.forcedMinimumVersion -eq '3.0') '发布预览由服务端计算普通和强制两种影响'
    Request PUT "$nextPath/publications/stable" (New-PublishRequest $next $true) 409 | Out-Null
    $oldRevision = $next.revision
    $next = Json PUT "$nextPath/publications/stable/forced" @{ revision = $next.revision; isForced = $true }
    Request PUT "$nextPath/publications/stable/forced" @{ revision = $oldRevision; isForced = $false } 409 | Out-Null
    Verify-Check '2.0' '3.0' '3.0' $true
    $next = Json PUT "$nextPath/publications/stable/forced" @{ revision = $next.revision; isForced = $false }
    Verify-Check '2.0' '3.0' '2.0' $false
    $next = Json PUT "$nextPath/publications/stable/forced" @{ revision = $next.revision; isForced = $true }
    $withdrawnNext = Json DELETE "$nextPath/publications/stable?revision=$($next.revision)"
    Verify-Check '1.0.0' '2.0' '2.0' $true
    $checks.Add('普通新版继承强制要求，渠道和平台隔离，显式修改及撤回重新计算，旧修订与隐式改标记被拒绝')
    $current = Json GET $path
    Json DELETE "$path/publications/stable?revision=$($current.revision)" -Bearer $credential.token | Out-Null
    Verify-Check '1.0.0' '-' '-' $false
    Request GET "/api/artifacts/$artifactId" | Out-Null
    $emptyEnvelope = Json GET '/api/updates/sqlite-check/stable/win-x64'
    $emptyCheck = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($emptyEnvelope.payload)) | ConvertFrom-Json
    Check ($emptyCheck.PSObject.Properties.Name -contains 'latest' -and $null -eq $emptyCheck.latest -and $emptyCheck.appId -eq 'sqlite-check') '无发布仍返回含显式 latest null 的签名检查结果'
    $emptyHistory = Json GET '/api/updates/sqlite-check/stable/win-x64/history'
    Check ($emptyHistory.items.Count -eq 0) '撤回后匿名历史不包含失效发布'
    Request GET '/api/updates/sqlite-check/preview/win-x64' | Out-Null
    $withdrawn = Json GET $path
    $releasePage = Json GET '/api/apps/sqlite-check/releases' -Bearer $credential.token
    $summary = $releasePage.items | Where-Object id -CEQ $withdrawn.id
    Check ($summary.sealed -and $summary.revision -eq $withdrawn.revision -and
        ($summary.publications.channel -join ',') -ceq 'preview,stable' -and
        $summary.publications[0].active -and !$summary.publications[1].active -and
        'artifacts' -cnotin $summary.PSObject.Properties.Name) '摘要保留按渠道排序的有效和撤回记录，不返回已上传归档'
    $republished = Json PUT "$path/publications/stable" (New-PublishRequest $withdrawn) $credential.token
    $checks.Add('撤回只影响目标渠道，冻结版本可重新发布')
    Request DELETE "/api/apps/sqlite-check/tokens/$($credential.id)" -Expected 204 | Out-Null
    Request GET $path -Bearer $credential.token -Expected 401 | Out-Null
    $unused = Json POST '/api/apps/sqlite-check/releases' @{ version = '4.0'; notes = ''; rids = @('win-x64') }
    $unused = Json PUT "/api/apps/sqlite-check/releases/$($unused.id)/artifacts/win-x64?revision=$($unused.revision)&fileName=app.zip&format=zip" $archive
    $deletedArtifact = $unused.artifacts[0].id
    $lockedArchive = $null
    try {
        if (!$DockerImage -and $IsWindows) {
            $lockedArchive = [IO.FileStream]::new((Join-Path $testData "apps/app-sqlite-check/artifacts/$deletedArtifact.zip"),
                [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
        }
        Request DELETE "/api/apps/sqlite-check/releases/$($unused.id)?revision=$($unused.revision)" -Expected 204 | Out-Null
        if ($lockedArchive) { Check (Artifact-Exists $deletedArtifact) '清理受占用时保留文件，已提交删除仍返回成功' }
    } finally { if ($lockedArchive) { $lockedArchive.Dispose() } }
    Request GET "/api/apps/sqlite-check/releases/$($unused.id)" -Expected 404 | Out-Null
    if (!$DockerImage -and $IsWindows) { Stop-Server; Start-Server }
    Check (!(Artifact-Exists $deletedArtifact)) '删除未发布草稿后回收实体归档'
    Verify-History $archive $second.publicKeyPem
    Request PUT '/api/system/administrator' @{ username = 'updated-admin'; password = "New-$password" } 204 | Out-Null
    $checks.Add('撤销令牌、草稿删除和管理员修改通过')

    if ($DockerImage) {
        Stop-Server
        Invoke-Docker @('run', '--rm', '-v', "$($volumeName):/data", '--entrypoint', '/bin/sh', $DockerImage,
            '-c', 'test -s /data/vernext.db && test ! -e /data/security/admin.json && test ! -e /data/apps/sqlite-check/catalog.json') | Out-Null
        $checks.Add('Docker 持久卷包含 SQLite 数据库且没有旧 JSON 文件')
    } else {
        Stop-Server -Gracefully
        $databasePath = Join-Path $testData 'vernext.db'
        $wal = [IO.FileInfo]::new("$databasePath-wal")
        $walLength = if ($wal.Exists) { $wal.Length } else { 0 }
        Check ($walLength -eq 0) "正常停服后 WAL 不存在或为空（$walLength 字节）"
        [IO.File]::Delete($wal.FullName)
        [IO.File]::Delete("$databasePath-shm")
        Check (!(Test-Path -LiteralPath "$databasePath-wal") -and !(Test-Path -LiteralPath "$databasePath-shm")) '重启前确认没有 WAL 和 SHM'
        Start-Server
        $login = Login 'updated-admin' "New-$password"
        Check ($login.authenticated -and $login.username -ceq 'updated-admin') '无 WAL 和 SHM 时重启并使用已更新的管理员登录'
        Stop-Server -Gracefully
        Check ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($databasePath), 0, 15) -eq 'SQLite format 3') '真实 SQLite 文件持久化服务元数据'
        Check (!(Test-Path (Join-Path $testData 'security/admin.json')) -and !(Test-Path (Join-Path $testData 'apps/sqlite-check/catalog.json'))) '没有旧 JSON 持久化路径'
        Verify-StorageProtection $republished $withdrawnNext
    }
    if ($BaselineServerPath) { Verify-Schema4Upgrade $archive (Get-FileHash -LiteralPath $archivePath).Hash }
    $report = [ordered]@{
        checkedAt = [DateTimeOffset]::UtcNow
        server = $ServerPath
        serverVersion = $serverVersion
        image = $DockerImage
        volume = $(if ($DockerImage) { $volumeName })
        sdk = $sdk
        rid = $hostRid
        os = $os
        serverSha256 = $serverSha256
        checkCount = $checks.Count
        checks = $checks.ToArray()
    }
    if ($DockerImage) { $report.imagePlatform = $imagePlatform }
    if ($BaselineServerPath) {
        $report.baselineVersion = $script:baselineVersion
        $report.baselineServerSha256 = $baselineServerSha256
        $report.schema4Checks = $script:schema4Checks
    }
    $report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputRoot 'report.json') -Encoding utf8
    Write-Host "Server verification passed ($($checks.Count) checks): $OutputRoot"
} finally {
    if ($script:started) { Server-Log | Set-Content -LiteralPath (Join-Path $OutputRoot 'last-server.log') -Encoding utf8 }
    Stop-Server
}
