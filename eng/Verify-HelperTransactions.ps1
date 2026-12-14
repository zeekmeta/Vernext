#requires -Version 7.0
param(
    [Parameter(Mandatory)][string] $HelperPath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

# 只通过最终 helper 的 CLI 和落盘文件验收。每轮使用新目录，保留现场及报告供复核。
$ErrorActionPreference = 'Stop'
$helper = (Resolve-Path -LiteralPath $HelperPath).Path
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Use a new transaction verification directory.' }
New-Item -ItemType Directory -Path $root | Out-Null
$checks = [Collections.Generic.List[string]]::new()
$skipped = [Collections.Generic.List[string]]::new()
$limit = 64 * 1024

# 与应用使用相同的共享锁原语。文件身份取自当前卷，rename 前后按身份验证恢复。
Add-Type -Namespace VernextTest -Name TransactionNative -MemberDefinition @'
/// <summary>
/// 在 Windows 取得与 SDK 兼容的共享区间锁。
/// </summary>
[DllImport("kernel32.dll", SetLastError = true)]
public static extern bool LockFileEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint flags, uint reserved,
    uint low, uint high, ref System.Threading.NativeOverlapped overlapped);
/// <summary>
/// 打开 Windows 目录或文件，用于查询其真实身份。
/// </summary>
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share,
    IntPtr security, uint creation, uint flags, IntPtr template);
/// <summary>
/// 查询 Windows 文件句柄对应的卷序列号与条目索引。
/// </summary>
[DllImport("kernel32.dll", SetLastError = true)]
public static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, [Out] uint[] info);
/// <summary>
/// 在 Unix 取得与 SDK 兼容的共享文件锁。
/// </summary>
[DllImport("libc", SetLastError = true)]
public static extern int flock(int fd, int operation);
/// <summary>
/// 查询 macOS 子进程的启动标识，供 helper 核对父进程身份。
/// </summary>
[DllImport("/usr/lib/libproc.dylib", SetLastError = true)]
public static extern int proc_pidinfo(int pid, int flavor, ulong arg, [Out] byte[] buffer, int size);
'@

function Get-EntryIdentity([string] $Path) {
    if (!$IsWindows) {
        $identity = if ($IsMacOS) { & stat -f '%d:%i' $Path } else { & stat -c '%d:%i' $Path }
        if ($LASTEXITCODE -ne 0 -or $identity -notmatch '^\d+:\d+$') { throw "Cannot identify $Path." }
        return $identity
    }
    $file = [VernextTest.TransactionNative]::CreateFileW($Path, 0, 7, 0, 3, 0x02000000, 0)
    try {
        # BY_HANDLE_FILE_INFORMATION 中卷序列号和文件索引的高、低两部分。
        $info = [uint32[]]::new(13)
        if ($file.IsInvalid -or ![VernextTest.TransactionNative]::GetFileInformationByHandle($file, $info)) {
            throw "Cannot identify $Path."
        }
        return "$($info[7]):$($info[11]):$($info[12])"
    } finally { $file.Dispose() }
}

function Open-ApplicationLease($Case, [switch] $Exclusive) {
    $lease = [IO.File]::Open((Join-Path $Case.State 'install.lock'), 'OpenOrCreate', 'ReadWrite', 'ReadWrite, Delete')
    try {
        if ($IsWindows) {
            $overlapped = [Threading.NativeOverlapped]::new()
            $flags = if ($Exclusive) { 3 } else { 1 }
            $locked = [VernextTest.TransactionNative]::LockFileEx($lease.SafeFileHandle, $flags, 0,
                [uint32]::MaxValue, [uint32]::MaxValue, [ref]$overlapped)
        } else {
            $flags = if ($Exclusive) { 6 } else { 5 }
            $locked = [VernextTest.TransactionNative]::flock($lease.SafeFileHandle.DangerousGetHandle().ToInt32(), $flags) -eq 0
        }
        if (!$locked) { throw 'Cannot acquire the shared application lease.' }
        return $lease
    } catch { $lease.Dispose(); throw }
}

function Get-ParentIdentity([Diagnostics.Process] $Process) {
    if ($IsWindows) { $token = $Process.StartTime.ToUniversalTime().ToFileTimeUtc() }
    elseif ($IsMacOS) {
        # Darwin proc_bsdinfo 最后两个 uint64 为启动秒数和微秒数。
        $info = [byte[]]::new(136)
        if ([VernextTest.TransactionNative]::proc_pidinfo($Process.Id, 3, 0, $info, $info.Length) -ne $info.Length) {
            throw 'Cannot identify the test parent process.'
        }
        $token = [BitConverter]::ToUInt64($info, 120) * 1000000 + [BitConverter]::ToUInt64($info, 128)
    } else {
        $stat = [IO.File]::ReadAllText("/proc/$($Process.Id)/stat")
        $token = [uint64]($stat.Substring($stat.LastIndexOf(')') + 1).Trim().Split(' ')[19])
    }
    return @{ pid = $Process.Id; startToken = $token }
}

function Write-Record([string] $Path, $Record) {
    [IO.File]::WriteAllText($Path, ($Record | ConvertTo-Json -Compress -Depth 8))
}

# 通过 JsonElement 去掉 PowerShell 对象包装，按协议的紧凑 JSON 和转义规则生成完整记录。
function Get-RecordBytes($Record) {
    $document = [Text.Json.JsonDocument]::Parse(($Record | ConvertTo-Json -Compress -Depth 8))
    try { return ,[Text.Json.JsonSerializer]::SerializeToUtf8Bytes($document.RootElement, [Text.Json.JsonElement]) }
    finally { $document.Dispose() }
}

function Add-ZipFile($Zip, [string] $Name, [string] $Content, [int] $Mode = 0x1a4) {
    $entry = $Zip.CreateEntry($Name)
    $entry.ExternalAttributes = (0x8000 -bor $Mode) -shl 16
    $stream = $entry.Open()
    try { $stream.Write([Text.Encoding]::UTF8.GetBytes($Content)) } finally { $stream.Dispose() }
}

function New-Operation([string] $Name, [string] $Version = '2.0.0', [string] $Bundle = 'valid', [switch] $Restart,
    [int] $ExtraFiles = 0, [switch] $CountRestarts) {
    $scenario = Join-Path $root $Name
    $install = Join-Path $scenario $(if ($IsMacOS) { 'App.app' } else { 'App' })
    $state = if ($IsMacOS) { Join-Path $scenario '.App.app.vernext-update' } else { Join-Path $install '.vernext' }
    $id = [guid]::NewGuid().ToString('N')
    $work = Join-Path $state $id
    [void][IO.Directory]::CreateDirectory($install)
    [void][IO.Directory]::CreateDirectory($work)
    $versionPath = Join-Path $install 'version.txt'
    if (![IO.File]::Exists($versionPath)) { [IO.File]::WriteAllText($versionPath, 'old') }
    $payload = Join-Path $work 'payload'
    $entry = if ($IsMacOS) { 'Contents/MacOS/App' } elseif ($IsWindows) { 'App.exe' } else { 'App' }
    $zip = [IO.Compression.ZipFile]::Open($payload, 'Create')
    try {
        Add-ZipFile $zip 'version.txt' $Version
        for ($index = 0; $index -lt $ExtraFiles; $index++) { Add-ZipFile $zip "application-asset-$index.txt" 'data' }
        if ($IsMacOS -and $Bundle -ne 'missing-plist') {
            $value = switch ($Bundle) {
                'integer' { '<integer>123</integer>' }
                'path' { '<string>./App</string>' }
                default { '<string>App</string>' }
            }
            Add-ZipFile $zip 'Contents/Info.plist' ('<?xml version="1.0"?><plist version="1.0"><dict><key>CFBundleExecutable</key>' + $value + '</dict></plist>')
        }
        if ($CountRestarts) {
            # 仅此 Windows 测试把系统自带的命令解释器作为应用入口，每次启动追加一行。
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path ([Environment]::SystemDirectory) 'cmd.exe'), $entry)
        } elseif (($IsMacOS -or $Restart) -and $Bundle -ne 'missing-entry') {
            $executable = if ($Bundle -eq 'integer') { 'Contents/MacOS/123' } else { $entry }
            $program = if ($IsMacOS) { "#!/bin/sh`nexit 0`n" } else { "#!/vernext-test-missing-interpreter`n" }
            Add-ZipFile $zip $executable $program $(if ($Bundle -eq 'no-execute') { 0x1a4 } else { 0x1ed })
        }
    } finally { $zip.Dispose() }
    $plan = @{
        schemaVersion = 2; operationId = $id; installDirectory = $install; targetVersion = $Version
        package = @{
            path = $payload; size = (Get-Item -LiteralPath $payload).Length; sha256 = (Get-FileHash -LiteralPath $payload).Hash
            format = 'zip'; maxExpandedBytes = 1048576; maxEntries = 1000
        }
        parentProcess = $null; waitTimeoutSeconds = 20; restart = $null; preservePaths = @()
    }
    if ($CountRestarts) {
        $plan.restart = @{ entryPoint = $entry; arguments = @('/d', '/c', 'echo started>>restarts.txt') }
    } elseif ($Restart) { $plan.restart = @{ entryPoint = $entry; arguments = @() } }
    $planPath = Join-Path $work 'plan.json'
    Write-Record $planPath $plan
    return @{
        Name = $Name; Plan = $plan; PlanPath = $planPath; State = $state; Work = $work; VersionPath = $versionPath
        Staged = Join-Path $work $(if ($IsMacOS) { 'staged.app' } else { 'staged' })
        Backup = Join-Path $work 'backup'; Journal = Join-Path $state 'current.json'; Prepared = Join-Path $work 'prepared.json'
        Result = Join-Path $work 'result.json'; Started = Join-Path $work 'started.json'
    }
}

function New-Journal($Case, [string] $Phase) {
    return @{
        schemaVersion = 2; phase = $Phase; plan = $Case.Plan; files = !$IsMacOS
        planSha256 = (Get-FileHash -LiteralPath $Case.PlanPath).Hash.ToLowerInvariant()
        oldDirectoryId = Get-EntryIdentity $Case.Plan.installDirectory
        newDirectoryId = Get-EntryIdentity $Case.Staged
    }
}

function Complete-Helper($Child, [int] $Expected, [string] $ErrorPattern) {
    $process = $Child.Process
    try {
        if (!$process.WaitForExit(30000)) { $process.Kill(); $process.WaitForExit(); throw "$($Child.Name) timed out." }
        $message = $Child.Errors.GetAwaiter().GetResult()
        if ($process.ExitCode -ne $Expected -or ($ErrorPattern -and $message -notmatch $ErrorPattern)) {
            throw "$($Child.Name) expected exit $Expected, got $($process.ExitCode). $message"
        }
    } finally { $process.Dispose() }
}

function Invoke-Helper($Case, [string] $Action, [int] $Expected = 0, [string] $ErrorPattern, [switch] $Async, [switch] $NoRestart) {
    $start = [Diagnostics.ProcessStartInfo]::new($helper)
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true; $start.RedirectStandardError = $true
    $start.ArgumentList.Add($Action)
    if ($Action -eq 'recover') { $start.ArgumentList.Add('--install'); $start.ArgumentList.Add($Case.Plan.installDirectory) }
    else { $start.ArgumentList.Add('--plan'); $start.ArgumentList.Add($Case.PlanPath) }
    if ($NoRestart) { $start.ArgumentList.Add('--no-restart') }
    $process = [Diagnostics.Process]::Start($start)
    $child = @{ Process = $process; Errors = $process.StandardError.ReadToEndAsync(); Name = "$($Case.Name) $Action" }
    if ($Async) { return $child }
    Complete-Helper $child $Expected $ErrorPattern
}

function Assert-Result($Case, [string] $Installation, [string] $Restart = 'notRequested') {
    $bytes = [IO.File]::ReadAllBytes($Case.Result)
    if ($bytes.Length -gt $limit) { throw "$($Case.Name) result exceeds 64 KiB." }
    $outcome = [Text.UTF8Encoding]::new($false, $true).GetString($bytes) | ConvertFrom-Json -AsHashtable
    if ($outcome.installation -cne $Installation -or $outcome.restart -cne $Restart -or
        $outcome.schemaVersion -ne 2 -or $outcome.operationId -cne $Case.Plan.operationId -or
        $outcome.targetVersion -cne $Case.Plan.targetVersion -or $outcome.planSha256 -ne (Get-FileHash -LiteralPath $Case.PlanPath).Hash) {
        throw "$($Case.Name) unexpected result or identity in $($Case.Result)."
    }
}

function Assert-Replay($Case, [int] $ExitCode) {
    # 移走首次接管信号，防止仅对比内容而漏掉同样字节的重复写入。
    if ([IO.File]::Exists($Case.Started)) { [IO.File]::Move($Case.Started, "$($Case.Started).first") }
    $hash = (Get-FileHash -LiteralPath $Case.Result).Hash
    $version = [IO.File]::ReadAllText($Case.VersionPath)
    $readOnly = ![IO.File]::Exists($Case.Journal)
    if ($readOnly) {
        [IO.File]::SetLastWriteTimeUtc($Case.Result, [datetime]::UnixEpoch.AddYears(40))
        $written = [IO.File]::GetLastWriteTimeUtc($Case.Result)
    }
    $lease = Open-ApplicationLease $Case
    try { Invoke-Helper $Case apply $ExitCode } finally { $lease.Dispose() }
    if ($readOnly) {
        # 独占占用可进一步证明无 journal 的重放连共享安装锁也没有申请。
        $lease = Open-ApplicationLease $Case -Exclusive
        try { Invoke-Helper $Case apply $ExitCode } finally { $lease.Dispose() }
    }
    if ([IO.File]::Exists($Case.Started) -or $hash -ne (Get-FileHash -LiteralPath $Case.Result).Hash -or
        ($readOnly -and [IO.File]::GetLastWriteTimeUtc($Case.Result) -ne $written) -or
        $version -cne [IO.File]::ReadAllText($Case.VersionPath)) { throw "$($Case.Name) replay changed the transaction." }
}

function Add-PassedCheck([string] $Name) {
    $checks.Add($Name)
    Write-Output "Passed helper transaction: $Name"
}

# 堵住结果临时文件，让真实 helper 停在回滚终态已落盘、结果尚未写出的边界。
function Assert-InterruptedRollback($Case, [string] $Action, [string] $Expected, [int] $JournalBytes = 0) {
    $blocker = "$($Case.Result).tmp"
    [void][IO.Directory]::CreateDirectory($blocker)
    try { Invoke-Helper $Case $Action 5 } finally { [IO.Directory]::Delete($blocker) }
    $record = Get-Content -LiteralPath $Case.Journal -Raw | ConvertFrom-Json
    if ($record.phase -cne 'rolledBack' -or $record.rollbackInstallation -cne $Expected -or
        (Test-Path -LiteralPath $Case.Result) -or [IO.File]::ReadAllText($Case.VersionPath) -cne 'old' -or
        ($JournalBytes -and (Get-Item -LiteralPath $Case.Journal).Length -ne $JournalBytes)) {
        throw "$($Case.Name) failed to persist the expected rollback journal before writing the result."
    }
    $lease = Open-ApplicationLease $Case
    try { Invoke-Helper $Case recover } finally { $lease.Dispose() }
    Assert-Result $Case $Expected
    if ((Test-Path -LiteralPath $Case.Journal) -or (Test-Path -LiteralPath $Case.Backup) -or
        (Test-Path -LiteralPath $Case.Staged) -or [IO.File]::ReadAllText($Case.VersionPath) -cne 'old') {
        throw "$($Case.Name) did not finish the interrupted rollback."
    }
}

# 先取得真实目录身份，再调整夹具中的计划及其摘要，精确命中安装锁内的容量复核。
foreach ($size in 65535, 65536, 65537) {
    $case = New-Operation "journal-$size"
    Invoke-Helper $case prepare
    $journal = New-Journal $case rolledBack
    $journal.files = $false
    $journal.rollbackInstallation = 'unchanged'
    $case.Plan.targetVersion += '中🔒+"<>&\'
    $case.Plan.targetVersion += 'v' * ($size - (Get-RecordBytes $journal).Length)
    Write-Record $case.PlanPath $case.Plan
    $prepared = Get-Content -LiteralPath $case.Prepared -Raw | ConvertFrom-Json
    $prepared.planSha256 = (Get-FileHash -LiteralPath $case.PlanPath).Hash.ToLowerInvariant()
    Write-Record $case.Prepared $prepared
    # 指纹不符应在任何移动前触发最长的 rolledBack / unchanged 记录。
    [IO.File]::AppendAllText((Join-Path $case.Staged 'version.txt'), 'changed')
    if ($size -le $limit) {
        Assert-InterruptedRollback $case apply unchanged $size
    } else {
        Invoke-Helper $case apply 1 'Transaction record is too large'
        Assert-Result $case unchanged
        if ((Test-Path -LiteralPath $case.Journal) -or !(Test-Path -LiteralPath $case.Staged) -or
            [IO.File]::ReadAllText($case.VersionPath) -cne 'old') { throw 'Oversized journal escaped preflight.' }
        $journal.planSha256 = $prepared.planSha256
        $bytes = Get-RecordBytes $journal
        if ($bytes.Length -ne $size) { throw 'Incorrect oversized journal fixture.' }
        [IO.File]::WriteAllBytes($case.Journal, $bytes)
        Invoke-Helper $case recover 5 'Local JSON is empty or too large'
        if (!(Test-Path -LiteralPath $case.Staged) -or (Get-Item -LiteralPath $case.Journal).Length -ne $size) {
            throw 'Rejected journal lost recovery material.'
        }
    }
    Add-PassedCheck "Full rollback journal boundary at $size bytes"
}

# 同一个字段占满计划和结果的实际 UTF-8 空间。刚好 64 KiB 的计划仍可读取，但再包一层 journal 必须拒绝。
foreach ($mode in 'reject', 'apply', 'before-moves', 'recover') {
    # 普通目录额外生成足够的真实条目，让 files.json 的写入和清理读取都跨过 64 KiB。
    $extra = if (!$IsMacOS -and $mode -eq 'apply') { 600 } else { 0 }
    $case = New-Operation "budget-$mode" -ExtraFiles $extra
    $available = $limit - (Get-Item -LiteralPath $case.PlanPath).Length
    if ($mode -ne 'reject') {
        $available = $limit - (Get-RecordBytes $case.Plan).Length - 512
    }
    $case.Plan.targetVersion += 'v' * $available
    Write-Record $case.PlanPath $case.Plan
    if ($mode -eq 'reject') {
        if ((Get-Item -LiteralPath $case.PlanPath).Length -ne $limit) { throw 'Incorrect boundary plan size.' }
        Invoke-Helper $case prepare 5 'Transaction record is too large'
        [IO.File]::AppendAllText($case.PlanPath, ' ')
        Invoke-Helper $case prepare 5 'Local JSON is empty or too large'
        if ((Test-Path -LiteralPath $case.Prepared) -or (Test-Path -LiteralPath $case.Staged) -or
            (Test-Path -LiteralPath $case.Journal) -or [IO.File]::ReadAllText($case.VersionPath) -ne 'old') {
            throw 'Oversized journal survived preparation or changed the installation.'
        }
        Add-PassedCheck '64 KiB plan rejected during journal preflight and larger plan rejected on read'
        continue
    }
    Invoke-Helper $case prepare
    if ($mode -eq 'apply') {
        $journal = New-Journal $case committed
        Invoke-Helper $case apply
        Assert-Result $case installed
        if ([IO.File]::ReadAllText($case.VersionPath) -ne '2.0.0') { throw 'Near-limit plan did not install.' }
        if ($extra -and (Get-Item -LiteralPath (Join-Path $case.Work 'files.json')).Length -le $limit) {
            throw 'File transaction did not exercise the separate files.json budget.'
        }
        Assert-Replay $case 0
        # 模拟结果已写入、尚未来得及清除 committed 的中断。此时新应用已经持有共享租约。
        Write-Record $case.Journal $journal
        Assert-Replay $case 0
        $check = 'Near-limit apply and installed replay with and without committed journal'
    } else {
        # 普通目录两例都已有文件清单；macOS 两例都没有清单。回滚状态只取决于实际移动。
        $journal = New-Journal $case prepared
        if (!$IsMacOS) {
            [void][IO.Directory]::CreateDirectory($case.Backup)
            $new = Join-Path $case.Staged 'version.txt'
            $change = @{ path = 'version.txt'; oldId = Get-EntryIdentity $case.VersionPath; newId = Get-EntryIdentity $new }
            Write-Record (Join-Path $case.Work 'files.json') @{ backupId = Get-EntryIdentity $case.Backup; changes = @($change); links = @() }
        }
        Write-Record $case.Journal $journal
        if ($mode -eq 'before-moves') {
            Assert-InterruptedRollback $case recover unchanged
            $check = 'Recovery before the first move stays unchanged after interrupted result persistence'
        } else {
            if ($IsMacOS) { [IO.Directory]::Move($case.Plan.installDirectory, $case.Backup) }
            else {
                [IO.File]::Move($case.VersionPath, (Join-Path $case.Backup '0'))
                [IO.File]::Move($new, $case.VersionPath)
            }
            Assert-InterruptedRollback $case recover restored
            $check = 'Recovery after a real move stays restored after interrupted result persistence'
        }
    }
    if ((Test-Path -LiteralPath $case.Journal) -or (Test-Path -LiteralPath $case.Backup) -or
        (Test-Path -LiteralPath $case.Staged)) { throw "$mode left pending transaction materials." }
    Add-PassedCheck $check
}

foreach ($state in 'restored', 'unchanged') {
    $case = New-Operation "rollback-$state"
    Invoke-Helper $case prepare
    $journal = New-Journal $case rolledBack
    $journal.rollbackInstallation = $state
    Write-Record $case.Journal $journal
    $prior = @{
        schemaVersion = 2; operationId = $case.Plan.operationId; targetVersion = $case.Plan.targetVersion
        planSha256 = $journal.planSha256; installation = $state; restart = 'notRequested'
        error = '原始失败 🔒'; warnings = @('cleanup', '原始警告')
    }
    Write-Record $case.Result $prior
    # 两个入口都必须在共享运行租约下承认真实终态，并保留原始诊断。
    Assert-Replay $case 1
    if (Test-Path -LiteralPath $case.Journal) { throw "Apply did not finish $state cleanup." }
    Write-Record $case.Journal $journal
    $lease = Open-ApplicationLease $case
    try { Invoke-Helper $case recover 1 } finally { $lease.Dispose() }
    Assert-Result $case $state
    $after = Get-Content -LiteralPath $case.Result -Raw | ConvertFrom-Json
    if ($after.error -cne $prior.error -or ($after.warnings -join '|') -cne ($prior.warnings -join '|') -or
        (Test-Path -LiteralPath $case.Journal) -or (Test-Path -LiteralPath $case.Staged)) {
        throw "Lost $state diagnostics or failed to clean up rolledBack."
    }
    Assert-Replay $case 1
    Add-PassedCheck "Preserve rolledBack $state diagnostics and exit code"
}

# 逐个破坏身份、格式或阶段关系，确认拒绝时没有接管、回写旧结果或删除恢复材料。
$case = New-Operation 'invalid-records'
Invoke-Helper $case prepare
$journal = New-Journal $case prepared
Write-Record $case.Journal $journal
$journalHash = (Get-FileHash -LiteralPath $case.Journal).Hash
foreach ($invalid in 'schemaVersion', 'operationId', 'targetVersion', 'planSha256', 'corrupt', 'oversized', 'contradiction', 'recoveryRequired') {
    $outcome = @{
        schemaVersion = 2; operationId = $case.Plan.operationId; targetVersion = $case.Plan.targetVersion
        planSha256 = $journal.planSha256; installation = 'recoveryRequired'; restart = 'notRequested'; error = 'retain'; warnings = @()
    }
    switch ($invalid) {
        'schemaVersion' { $outcome.schemaVersion++ }
        'operationId' { $outcome.operationId = 'a' * 32 }
        'targetVersion' { $outcome.targetVersion = '0.0.0' }
        'planSha256' { $outcome.planSha256 = 'f' * 64 }
        'contradiction' { $outcome.installation = 'installed'; $outcome.error = $null }
    }
    if ($invalid -eq 'corrupt') { [IO.File]::WriteAllText($case.Result, '{') } else { Write-Record $case.Result $outcome }
    if ($invalid -eq 'oversized') { [IO.File]::AppendAllText($case.Result, ' ' * ($limit + 1 - (Get-Item -LiteralPath $case.Result).Length)) }
    $resultHash = (Get-FileHash -LiteralPath $case.Result).Hash
    Invoke-Helper $case apply $(if ($invalid -eq 'recoveryRequired') { 2 } else { 5 })
    if ((Test-Path -LiteralPath $case.Started) -or !(Test-Path -LiteralPath $case.Staged) -or
        (Get-FileHash -LiteralPath $case.Journal).Hash -ne $journalHash -or (Get-FileHash -LiteralPath $case.Result).Hash -ne $resultHash -or
        [IO.File]::ReadAllText($case.VersionPath) -ne 'old') { throw "Changed $invalid recovery evidence." }
}
foreach ($invalid in 'committed', 'rolledBack', 'missing', 'unknown', 'unexpected', 'mismatch', 'combined', 'casing', 'duplicate') {
    $journal = New-Journal $case rolledBack
    $outcome.installation = 'unchanged'
    switch ($invalid) {
        'committed' { $journal.phase = 'committed' }
        'rolledBack' { $journal.rollbackInstallation = 'unchanged'; $outcome.installation = 'installed' }
        'missing' { } # 缺少回滚状态，即使有结果文件也不能猜测。
        'unknown' { $journal.rollbackInstallation = 'installed'; $outcome.installation = 'busy' }
        'unexpected' { $journal.phase = 'prepared'; $journal.rollbackInstallation = 'unchanged'; $outcome.installation = 'busy' }
        'mismatch' { $journal.rollbackInstallation = 'restored' }
        'combined' { $journal.phase = 'oldMoved,newActivated'; $outcome.installation = 'busy' }
        'casing' { $journal.phase = 'Committed'; $outcome.installation = 'busy' }
        'duplicate' { $journal.rollbackInstallation = 'unchanged' }
    }
    Write-Record $case.Journal $journal
    if ($invalid -eq 'duplicate') {
        $json = [IO.File]::ReadAllText($case.Journal)
        [IO.File]::WriteAllText($case.Journal, '{"rollbackInstallation":"restored",' + $json.Substring(1))
    }
    Write-Record $case.Result $outcome
    $resultHash = (Get-FileHash -LiteralPath $case.Result).Hash
    $journalHash = (Get-FileHash -LiteralPath $case.Journal).Hash
    Invoke-Helper $case apply 5
    Invoke-Helper $case recover 5
    if ((Test-Path -LiteralPath $case.Started) -or !(Test-Path -LiteralPath $case.Staged) -or
        (Get-FileHash -LiteralPath $case.Journal).Hash -ne $journalHash -or (Get-FileHash -LiteralPath $case.Result).Hash -ne $resultHash) {
        throw "Invalid journal state '$invalid' was not retained."
    }
}
$case = New-Operation 'invalid-restart'
Invoke-Helper $case prepare
$outcome = @{
    schemaVersion = 2; operationId = $case.Plan.operationId; targetVersion = $case.Plan.targetVersion
    planSha256 = (Get-FileHash -LiteralPath $case.PlanPath).Hash.ToLowerInvariant()
    installation = 'installed'; restart = 'started'; error = $null; warnings = @()
}
Write-Record $case.Result $outcome
Assert-Replay $case 5
Add-PassedCheck 'Reject mismatched, corrupt, contradictory and recoveryRequired records without replacing evidence'

$case = New-Operation restart-failed -Restart
Invoke-Helper $case prepare
$journal = New-Journal $case committed
if ($IsMacOS) {
    # LaunchServices 接受请求和实际启动是两件事。macOS 重放已记录的失败，避免依赖桌面会话。
    Invoke-Helper $case apply -NoRestart
    $outcome = Get-Content -LiteralPath $case.Result -Raw | ConvertFrom-Json
    $outcome.restart = 'failed'; $outcome.error = 'LaunchServices rejected the application restart.'
    Write-Record $case.Result $outcome
    $skipped.Add('Live restart rejection depends on macOS LaunchServices')
} else {
    Invoke-Helper $case apply 3
}
Assert-Result $case installed failed
Assert-Replay $case 3
Write-Record $case.Journal $journal
Assert-Replay $case 3
if (Test-Path -LiteralPath $case.Journal) { throw 'Restart failure prevented committed cleanup.' }
Add-PassedCheck 'Restart failure replays exit 3 under the new application lease'

if ($IsWindows) {
    $case = New-Operation restart-result-busy -CountRestarts
    Invoke-Helper $case prepare
    # 预先以 FILE_READ_ATTRIBUTES、共享读和删除创建临时文件，允许两套 helper 写入并首次改名。
    # 句柄随文件变为 result.json，确定性地占用 requested 结果，无需抢在第二次替换前打开它。
    $held = [VernextTest.TransactionNative]::CreateFileW("$($case.Result).tmp", 0x80, 5, 0, 1, 0x80, 0)
    try {
        if ($held.IsInvalid) { throw 'Cannot hold the first restart result.' }
        Invoke-Helper $case apply 5 'Cannot replace transaction record'
    } finally { $held.Dispose() }

    Assert-Result $case installed requested
    $pending = Get-Content -LiteralPath "$($case.Result).tmp" -Raw | ConvertFrom-Json
    if ($pending.restart -cne 'started' -or $pending.operationId -cne $case.Plan.operationId) {
        throw 'Expected the final restart result to remain in the temporary file.'
    }
    $log = [IO.File]::ReadAllText((Join-Path $case.Work 'helper.log'))
    $failure = $log -split '\r?\n' | Where-Object { $_ -match 'Cannot save final restart result' }
    if (@($failure).Count -ne 1 -or $failure -notmatch 'result\.json' -or $failure -notmatch 'started' -or
        $failure -notmatch 'os error (5|32|33)\b' -or $failure -notmatch '[1-9]\d* retries in (\d+) ms' -or
        [int]$Matches[1] -lt 2000 -or [IO.File]::Exists($case.Journal)) {
        throw "Missing final restart timeout diagnostic or unexpected pending journal. $log"
    }
    $restartMarker = Join-Path $case.Plan.installDirectory 'restarts.txt'
    if ([IO.File]::ReadAllText($restartMarker).Trim() -cne 'started') { throw 'Expected exactly one initial restart.' }
    Assert-Replay $case 0
} else {
    $skipped.Add('Windows transaction record sharing requires Windows.')
}

if ($IsMacOS) {
    foreach ($invalid in 'missing-plist', 'integer', 'path', 'missing-entry', 'no-execute') {
        $case = New-Operation "bundle-$invalid" -Bundle $invalid
        Invoke-Helper $case prepare 5
        if ((Test-Path -LiteralPath $case.Prepared) -or (Test-Path -LiteralPath $case.Staged) -or
            [IO.File]::ReadAllText($case.VersionPath) -ne 'old') { throw "Invalid bundle $invalid was prepared." }
    }
    $case = New-Operation bundle-changed
    Invoke-Helper $case prepare
    [IO.File]::WriteAllText((Join-Path $case.Staged 'Contents/Info.plist'), '<plist/>')
    Invoke-Helper $case apply 1
    Assert-Result $case unchanged
    if ([IO.File]::ReadAllText($case.VersionPath) -ne 'old') { throw 'Changed bundle replaced the old installation.' }
    $case = New-Operation bundle-valid
    Invoke-Helper $case prepare
    Invoke-Helper $case apply
    Assert-Result $case installed
    if (!(Test-Path -LiteralPath (Join-Path $case.Plan.installDirectory 'Contents/MacOS/App') -PathType Leaf)) {
        throw 'Valid bundle installation is missing its main executable.'
    }
    Add-PassedCheck 'macOS bundle validation and installation without Restart'
} else {
    $skipped.Add('macOS bundle CLI requires macOS. Bundle validation is also exercised by native tests.')
}

# 两份计划共用安装目录。让 A 确认接管后等待真实父进程，B 在旧应用租约下遇忙，待 A 完成再重试。
$first = New-Operation interleaved
$second = New-Operation interleaved '3.0.0'
$start = [Diagnostics.ProcessStartInfo]::new([Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
$start.UseShellExecute = $false; $start.CreateNoWindow = $true; $start.RedirectStandardInput = $true
if ([IO.Path]::GetFileNameWithoutExtension($start.FileName) -eq 'dotnet') { $start.ArgumentList.Add((Join-Path $PSHOME 'pwsh.dll')) }
foreach ($arg in '-NoProfile', '-NonInteractive', '-Command', '[void][Console]::ReadLine()') { $start.ArgumentList.Add($arg) }
$parent = [Diagnostics.Process]::Start($start)
$pending = $null
try {
    $first.Plan.parentProcess = Get-ParentIdentity $parent
    Write-Record $first.PlanPath $first.Plan
    Invoke-Helper $first prepare
    Invoke-Helper $second prepare
    $lease = Open-ApplicationLease $first
    try {
        $pending = Invoke-Helper $first apply -Async
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (![IO.File]::Exists($first.Started)) {
            if ($pending.Process.HasExited -or $timer.Elapsed.TotalSeconds -gt 10) { throw 'A did not acknowledge the plan.' }
            Start-Sleep -Milliseconds 10
        }
        Invoke-Helper $second apply 4
        Assert-Result $second busy
        if ($pending.Process.HasExited -or $parent.HasExited -or [IO.File]::ReadAllText($first.VersionPath) -ne 'old') {
            throw 'Interleaving did not hold A at its parent wait.'
        }
    } finally { $lease.Dispose() }
} finally {
    $parent.StandardInput.Close()
    try {
        if (!$parent.WaitForExit(10000)) { $parent.Kill(); $parent.WaitForExit(); throw 'Test parent did not exit.' }
        if ($parent.ExitCode -ne 0) { throw 'Test parent failed.' }
    } finally {
        $parent.Dispose()
        if ($pending) { Complete-Helper $pending 0 }
    }
}
Assert-Result $first installed
if ([IO.File]::ReadAllText($first.VersionPath) -ne '2.0.0') { throw 'A did not install after parent exit.' }
Invoke-Helper $second apply
Assert-Result $second installed
Assert-Replay $first 0
if ([IO.File]::ReadAllText($second.VersionPath) -ne '3.0.0' -or (Test-Path -LiteralPath $first.Journal)) {
    throw 'Replaying A changed the newer installation.'
}
Add-PassedCheck 'Interleaved plans, busy retry and stale replay after newer installation'

# 重启异步返回，待后续真实进程检查完成后再确认两次重放均未追加启动记录。
if ($IsWindows) {
    if ([IO.File]::ReadAllText($restartMarker).Trim() -cne 'started') { throw 'Replay launched the application again.' }
    Add-PassedCheck 'Windows restart result timeout preserves requested, logs the native error and starts the application only once'
}

foreach ($reason in $skipped) { Write-Output "Skipped helper transaction: $reason" }
@{ Passed = $checks.Count; Checks = $checks; Skipped = $skipped; HelperSha256 = (Get-FileHash -LiteralPath $helper).Hash } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $root 'report.json') -Encoding utf8
