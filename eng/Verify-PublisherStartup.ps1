#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PublisherPath,
    [string] $OutputRoot = ''
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Publisher startup verification requires Windows.' }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class VernextPublisherStartupWindow
{
    private delegate bool EnumWindowsCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder title, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    public static IntPtr Find(int processId, out string windowTitle)
    {
        IntPtr foundWindow = IntPtr.Zero;
        string foundTitle = string.Empty;
        var title = new StringBuilder(256);
        EnumWindows((window, parameter) =>
        {
            uint ownerId;
            GetWindowThreadProcessId(window, out ownerId);
            if (ownerId != processId || !IsWindowVisible(window) || GetWindowText(window, title, title.Capacity) == 0)
                return true;

            string candidateTitle = title.ToString();
            if (candidateTitle != "Vernext Publisher")
                return true;

            foundWindow = window;
            foundTitle = candidateTitle;
            return false;
        }, IntPtr.Zero);
        windowTitle = foundTitle;
        return foundWindow;
    }
}
'@

$PublisherPath = (Resolve-Path -LiteralPath $PublisherPath).Path
if (!$OutputRoot) { $OutputRoot = Join-Path $PSScriptRoot "../artifacts/publisher-startup/$([guid]::NewGuid().ToString('N'))" }
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot)
if (Test-Path -LiteralPath $OutputRoot) { throw 'Use a new output directory for this verification.' }
New-Item -ItemType Directory -Path $OutputRoot | Out-Null
$report = [ordered]@{
    Passed = $false
    CheckedAt = [DateTimeOffset]::UtcNow.ToString('o')
    PublisherPath = $PublisherPath
    PublisherSha256 = (Get-FileHash -LiteralPath $PublisherPath).Hash
    WindowTitle = ''
    ExitCode = $null
}
$process = $null
$windowTitle = ''
try {
    # 直接启动发行 EXE，覆盖探针引用 DLL 时无法发现的单文件解包和 WPF 初始化问题。
    $process = Start-Process -FilePath $PublisherPath -PassThru
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($process.HasExited) { throw "The published Publisher exited before opening its window: $($process.ExitCode)." }
        $window = [VernextPublisherStartupWindow]::Find($process.Id, [ref]$windowTitle)
        if ($window -ne [IntPtr]::Zero) { break }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'The published Publisher did not open its window within 30 seconds.' }
        Start-Sleep -Milliseconds 100
    } while ($true)
    $report.WindowTitle = $windowTitle
    if ($process.WaitForExit(3000)) { throw "The published Publisher exited during startup: $($process.ExitCode)." }
    $window = [VernextPublisherStartupWindow]::Find($process.Id, [ref]$windowTitle)
    if ($window -eq [IntPtr]::Zero) { throw 'The Publisher window disappeared during startup.' }
    if (![VernextPublisherStartupWindow]::PostMessage($window, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw 'Could not request a normal Publisher window close.'
    }
    if (!$process.WaitForExit(10000)) { throw 'The Publisher did not exit after its window was closed.' }
    if ($process.ExitCode -ne 0) { throw "Publisher exited with code $($process.ExitCode)." }
    $report.Passed = $true
} finally {
    if ($null -ne $process) {
        if (!$process.HasExited) {
            $window = [VernextPublisherStartupWindow]::Find($process.Id, [ref]$windowTitle)
            if ($window -ne [IntPtr]::Zero) {
                [void][VernextPublisherStartupWindow]::PostMessage($window, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)
            }
            if (!$process.WaitForExit(10000) -and !$process.HasExited) {
                try { $process.Kill($true) } catch { if (!$process.HasExited) { throw } }
                [void]$process.WaitForExit(5000)
            }
        }
        if ($process.HasExited) { $report.ExitCode = $process.ExitCode }
        $process.Dispose()
    }
    $report | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputRoot 'report.json') -Encoding utf8
}
Write-Output "Published Publisher startup passed: $OutputRoot/report.json"
