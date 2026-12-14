#requires -Version 7.0
param(
    [Parameter(Mandatory)][string] $HelperPath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

# 同一组最终字节通过 prepare CLI 验证两种实现，不依赖其内部解析或协议类型。
$ErrorActionPreference = 'Stop'
$helper = (Resolve-Path -LiteralPath $HelperPath).Path
$root = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $root) { throw 'Use a new archive verification directory.' }
New-Item -ItemType Directory -Path $root | Out-Null
$fixtures = Join-Path (Split-Path -Parent $PSScriptRoot) 'sdk/fixtures/archives'
$cases = @(
    @{ File = 'pax-size.tar.gz'; Entry = '目录/程序.txt' },
    @{ File = 'gnu-name.tar.gz'; Entry = ('目录/' + ('long' * 35) + '.txt') },
    @{ File = 'zip64.zip'; Entry = 'app.txt' },
    @{ File = 'pax-size-reset.tar.gz'; Entry = 'second.txt' },
    @{ File = 'zip64-extra.zip'; Entry = 'app.txt' },
    @{ File = 'zip64-budget-boundary.zip.gz'; Entry = 'app.txt' },
    @{ File = 'zip-bad-crc.zip'; ExpectFailure = $true },
    @{ File = 'tar-bad-checksum.tar.gz'; ExpectFailure = $true },
    @{ File = 'pax-hidden-newline.tar.gz'; Error = 'record'; Bytes = 32 * 1024 * 1024 },
    @{ File = 'pax-hidden-invalid-record.tar.gz'; Error = 'record'; Bytes = 32 * 1024 * 1024 },
    @{ File = 'zip64-extra-limit.zip.gz'; Error = 'resource'; Preflight = $true },
    @{ File = 'zip64-total-limit.zip.gz'; Error = 'resource'; Preflight = $true },
    @{ File = 'zip64-truncated.zip'; Error = 'boundary'; Preflight = $true },
    @{ File = 'zip64-short-record.zip'; Error = 'record size'; Preflight = $true },
    @{ File = 'zip64-overflow-record.zip'; Error = 'record size'; Preflight = $true },
    @{ File = 'zip64-record-gap.zip'; Error = 'boundary'; Preflight = $true },
    @{ File = 'pax-large.tar.gz'; Error = 'metadata' },
    @{ File = 'pax-declared.tar.gz'; Error = 'metadata' },
    @{ File = 'gnu-declared.tar.gz'; Error = 'metadata' },
    @{ File = 'pax-total.tar.gz'; Error = 'metadata' },
    @{ File = 'many-headers.tar.gz'; Error = 'structural'; Entries = 1 },
    @{ File = 'pax-file-limit.tar.gz'; Error = 'expanded'; Bytes = 1 },
    @{ File = 'zip-directory-limit.zip'; Error = 'resource' },
    @{ File = 'zip-ambiguous-end.zip'; Error = 'Ambiguous' }
)
$checks = @()
$details = @()
foreach ($case in $cases) {
    $scenario = Join-Path $root $case.File
    $name = if ($IsMacOS) { 'App.app' } else { 'App' }
    $install = Join-Path $scenario $name
    $id = [guid]::NewGuid().ToString('N')
    $work = if ($IsMacOS) { Join-Path $scenario ".$name.vernext-update/$id" } else { Join-Path $install ".vernext/$id" }
    New-Item -ItemType Directory -Path $install,$work | Out-Null
    $originalFile = Join-Path $install 'old.txt'
    [IO.File]::WriteAllText($originalFile, 'unchanged')
    $originalHash = (Get-FileHash -LiteralPath $originalFile).Hash
    $payload = Join-Path $work 'payload'
    $fixture = Join-Path $fixtures $case.File
    $packedZip = $case.File.EndsWith('.zip.gz')
    if ($packedZip) {
        # 还原压缩保存的 ZIP64 大型零填充，归档格式仍为 ZIP；两种 helper 消费完全相同的最终字节。
        $source = [IO.File]::OpenRead($fixture)
        try {
            $gzip = [IO.Compression.GZipStream]::new($source, [IO.Compression.CompressionMode]::Decompress)
            try {
                $output = [IO.File]::Create($payload)
                try { $gzip.CopyTo($output) } finally { $output.Dispose() }
            } finally { $gzip.Dispose() }
        } finally { $source.Dispose() }
    } else { Copy-Item -LiteralPath $fixture -Destination $payload }
    $payloadHash = (Get-FileHash -LiteralPath $payload).Hash
    $planPath = Join-Path $work 'plan.json'
    @{
        schemaVersion = 2; operationId = $id; installDirectory = $install; targetVersion = '2.0.0'
        package = @{
            path = $payload; size = (Get-Item -LiteralPath $payload).Length; sha256 = $payloadHash
            format = $(if ($case.File.EndsWith('.zip') -or $packedZip) { 'zip' } else { 'tar.gz' })
            maxExpandedBytes = $(if ($case.Bytes) { $case.Bytes } else { 1024 * 1024 })
            maxEntries = $(if ($case.Entries) { $case.Entries } else { 100 })
        }
        parentProcess = $null; waitTimeoutSeconds = 5; restart = $null; preservePaths = @()
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $planPath -Encoding utf8
    $start = [Diagnostics.ProcessStartInfo]::new($helper)
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true; $start.RedirectStandardError = $true
    foreach ($arg in @('prepare','--plan',$planPath)) { $start.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) { $process.Kill(); $process.WaitForExit(); throw 'Archive check timed out.' }
        $errorText = $errors.GetAwaiter().GetResult()
        $staged = Join-Path $work $(if ($IsMacOS) { 'staged.app' } else { 'staged' })
        $prepared = Test-Path -LiteralPath (Join-Path $work 'prepared.json')
        $stagedExists = (Test-Path -LiteralPath (Join-Path $work 'staged')) -or
            (Test-Path -LiteralPath (Join-Path $work 'staged.app'))
        if ($case.Error -or $case.ExpectFailure) {
            if ($process.ExitCode -eq 0) { throw "$($case.File): expected rejection, got exit code 0." }
            if ($case.Error -and !$errorText.Contains($case.Error, [StringComparison]::OrdinalIgnoreCase)) {
                throw "$($case.File): expected $($case.Error) rejection, got $($process.ExitCode): $errorText"
            }
            if ($prepared -or (($case.Preflight -or $case.ExpectFailure) -and $stagedExists)) {
                throw "$($case.File): rejection left a preparation record or staging."
            }
        } else {
            if ($process.ExitCode -ne 0) { throw "$($case.File): $errorText" }
            if (!$prepared) { throw "$($case.File): preparation record is missing." }
            if ([IO.File]::ReadAllText((Join-Path $staged $case.Entry)) -ne 'bounded payload') { throw 'PAX/GNU/ZIP64 content changed.' }
            $plist = [xml][IO.File]::ReadAllText((Join-Path $staged 'Contents/Info.plist'))
            $main = Join-Path $staged 'Contents/MacOS/ArchiveTest'
            if ($plist.plist.dict.key -cne 'CFBundleExecutable' -or $plist.plist.dict.string -cne 'ArchiveTest' -or
                !(Test-Path -LiteralPath $main -PathType Leaf)) { throw "$($case.File): missing bundle executable or metadata." }
            if ($IsMacOS -and !([int][IO.File]::GetUnixFileMode($main) -band 0x49)) { throw "$($case.File): executable mode lost." }
        }
        if ((Get-FileHash -LiteralPath $originalFile).Hash -ne $originalHash) { throw 'Preparation modified the installation.' }
        $checks += $case.File
        $details += @{
            File = $case.File; PayloadSha256 = $payloadHash; PayloadBytes = (Get-Item -LiteralPath $payload).Length
            ExitCode = $process.ExitCode; Error = $errorText.Trim(); Prepared = $prepared; StagingCreated = $stagedExists
        }
        Write-Output "Passed archive boundary: $($case.File)"
    } finally { $process.Dispose() }
}
@{ Passed = $checks.Count; Checks = $checks; Details = $details; HelperSha256 = (Get-FileHash -LiteralPath $helper).Hash } |
    ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $root 'report.json') -Encoding utf8
