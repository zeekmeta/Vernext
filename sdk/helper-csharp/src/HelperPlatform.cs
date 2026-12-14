using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Vernext.Directory.Internal.HelperProtocol;

namespace Vernext.Directory.Internal;

/// <summary>
/// 集中处理 helper 的文件身份、持久化、进程等待与重启平台差异。
/// </summary>
internal static partial class HelperPlatform
{
    /// <summary>
    /// 读取条目的卷/设备与文件编号组合，用于在同一文件系统移动后辨认原条目。
    /// </summary>
    internal static string EntryId(string path) => FileStatus(path).Id;
    /// <summary>
    /// 通过平台文件类型判断是否为常规文件，排除链接和特殊设备。
    /// </summary>
    internal static bool IsRegularFile(string path) => FileStatus(path).Kind == 0x8000;

    /// <summary>
    /// 一次读取暂存条目类型和 Unix 权限，拒绝特殊文件及 Windows 上的所有重解析点。
    /// </summary>
    internal static (bool Directory, bool Link, int? UnixMode) StagedEntry(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var attributes = File.GetAttributes(path);
            Require((attributes & FileAttributes.ReparsePoint) == 0, "Unsupported staged link.");
            Require((attributes & FileAttributes.Device) == 0, "Unsupported staged device.");
            return (InstallPaths.IsDirectory(attributes), false, null);
        }
        var mode = UnixStatus(path).Mode;
        var kind = mode & 0xf000;
        if (kind is not (0x4000 or 0x8000 or 0xa000)) throw new InvalidDataException($"'{path}' must be a regular file.");
        // 指纹沿用 UnixFileMode 的全部权限位，不包含文件类型位。
        return (kind == 0x4000, kind == 0xa000, mode & 0xfff);
    }

    /// <summary>
    /// 读取平台文件身份与类型；Windows 使用句柄信息，Unix 使用不跟随链接的状态查询。
    /// </summary>
    private static (string Id, int Kind) FileStatus(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            DirectoryFiles.RejectLink(path);
            using var handle = CreateFile(WindowsPath(path), 0, 7, 0, 3, 0x02000000, 0);
            if (handle.IsInvalid || GetFileInformationByHandle(handle, out var info) == 0) throw NativeError("Cannot identify file");
            return (FormattableString.Invariant($"{info.Volume}:{info.IndexHigh}:{info.IndexLow}"),
                (info.Attributes & 0x10) != 0 ? 0x4000 : 0x8000);
        }
        var status = UnixStatus(path);
        return (FormattableString.Invariant($"{status.Device}:{status.Inode}"), status.Mode & 0xf000);
    }

    /// <summary>
    /// 一次读取 Unix 条目的设备、inode 和类型权限位，不跟随符号链接。
    /// </summary>
    private static (ulong Device, ulong Inode, int Mode) UnixStatus(string path)
    {
        if (OperatingSystem.IsLinux())
        {
            if (Statx(-100, path, 0x100, 0x7ff, out var info) != 0) throw NativeError("Cannot identify file");
            var major = (ulong)info.DeviceMajor;
            var minor = (ulong)info.DeviceMinor;
            var device = (minor & 0xff) | ((major & 0xfff) << 8) | ((minor & ~0xffUL) << 12) | ((major & ~0xfffUL) << 32);
            return (device, info.Inode, info.Mode);
        }
        if (OperatingSystem.IsMacOS())
        {
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? DarwinLStat64(path, out var info) : DarwinLStat(path, out info);
            if (result != 0) throw NativeError("Cannot identify file");
            return (info.Device, info.Inode, info.Mode);
        }
        throw new PlatformNotSupportedException();
    }

    /// <summary>
    /// 将已写完的临时记录替换到最终路径，使用平台重命名语义。
    /// </summary>
    internal static void ReplaceFile(string source, string target) =>
        MoveFileWithRetry(source, target, 1 | 8, "Cannot replace transaction record");

    /// <summary>
    /// 在 Unix 刷新目录元数据，保证重命名记录提交到文件系统；Windows 不执行此调用。
    /// </summary>
    internal static void SyncDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        var descriptor = Open(path, OperatingSystem.IsLinux() ? 0x80000 : 0x1000000);
        if (descriptor < 0) throw NativeError("Cannot open directory for synchronization");
        using var handle = new SafeFileHandle(descriptor, ownsHandle: true);
        if (Fsync(handle) != 0) throw NativeError("Cannot synchronize directory");
    }

    /// <summary>
    /// 移动事务条目且保持文件身份，不使用跨卷复制回退；Windows 共享冲突有限重试。
    /// </summary>
    internal static void Move(string source, string target) =>
        MoveFileWithRetry(source, target, 8, "Cannot move transaction entry");

    /// <summary>
    /// Windows 仅对短暂占用重试原生重命名，保留调用方指定的覆盖与写穿标志。Unix 仍只重命名一次。
    /// </summary>
    private static void MoveFileWithRetry(string source, string target, uint flags, string message)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (Rename(source, target) != 0) throw NativeError(message);
            return;
        }
        source = WindowsPath(source);
        target = WindowsPath(target);
        var start = Stopwatch.GetTimestamp();
        var retries = 0;
        while (MoveFileEx(source, target, flags) == 0)
        {
            var code = Marshal.GetLastPInvokeError();
            if (code is not (5 or 32 or 33)) throw NativeError(message, code);
            var elapsedMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (elapsedMs >= 2000)
            {
                if (retries > 0) message += $" after {retries} retries in {elapsedMs} ms";
                throw NativeError(message, code);
            }
            Thread.Sleep((int)Math.Min(50, 2000 - elapsedMs));
            retries++;
        }
    }

    /// <summary>
    /// 让 Unix helper 脱离父进程会话，避免父应用退出后受其终端生命周期影响。
    /// </summary>
    internal static void Detach()
    {
        if (!OperatingSystem.IsWindows() && GetProcessGroup() != Environment.ProcessId && SetSession() == -1)
            throw NativeError("Cannot detach the update helper");
    }

    /// <summary>
    /// 原生 Windows 文件调用使用扩展绝对路径，与 BCL 对合法长路径的行为一致。
    /// </summary>
    private static string WindowsPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>
    /// 核对启动身份后等待原父进程退出；身份变化视为原进程退出，超时不强杀进程。
    /// </summary>
    /// <param name="parent">为空时不等待父进程。</param>
    /// <param name="seconds">允许等待的最大秒数，由计划校验限制范围。</param>
    internal static void WaitForParent(DirectoryParent? parent, int seconds)
    {
        if (parent is null) return;
        if (OperatingSystem.IsWindows())
        {
            Process process;
            try { process = Process.GetProcessById(checked((int)parent.Pid)); }
            catch (ArgumentException) { return; }
            using (process)
            {
                try
                {
                    if ((ulong)process.StartTime.ToUniversalTime().ToFileTimeUtc() != parent.StartToken) return;
                    Require(process.WaitForExit(seconds * 1000), "Timed out waiting for parent process. No process was terminated.");
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            return;
        }
        var start = Stopwatch.GetTimestamp();
        while (DirectoryNative.ProcessToken(checked((int)parent.Pid)) == parent.StartToken)
        {
            Require(Stopwatch.GetElapsedTime(start).TotalSeconds < seconds, "Timed out waiting for parent process. No process was terminated.");
            Thread.Sleep(50);
        }
    }

    /// <summary>
    /// 按平台请求启动新版；macOS 使用 LaunchServices，并将 Unix 标准流切到空设备。
    /// </summary>
    /// <remarks>请求成功不代表应用完成业务初始化或健康检查。</remarks>
    internal static void Restart(string install, string entry, string[] arguments)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "/usr/bin/open" : entry)
        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = install };
        if (OperatingSystem.IsMacOS())
        {
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add(install);
            start.ArgumentList.Add("--args");
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // apply 已脱离原会话。将本进程标准描述符切到 /dev/null，子进程自然继承，
        // 不建立会在 helper 退出后断开的重定向管道。
        if (!OperatingSystem.IsWindows())
        {
            var descriptor = Open("/dev/null", 2);
            if (descriptor < 0) throw NativeError("Cannot open null device");
            using var handle = new SafeFileHandle(descriptor, ownsHandle: true);
            for (var index = 0; index < 3; index++)
                if (Dup2(handle, index) < 0) throw NativeError("Cannot detach standard streams");
        }
        using var process = Process.Start(start) ?? throw new IOException("Cannot restart application.");
        if (OperatingSystem.IsMacOS())
        {
            process.WaitForExit();
            Require(process.ExitCode == 0, "LaunchServices rejected the application restart.");
        }
    }

    /// <summary>
    /// 通过系统 plutil 提取字符串类型的主程序名，禁用附加换行以保留原始文件名。
    /// </summary>
    internal static string BundleExecutable(string plist)
    {
        var start = new ProcessStartInfo("/usr/bin/plutil")
        { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var argument in new[] { "-extract", "CFBundleExecutable", "raw", "-expect", "string", "-n", "-o", "-", plist })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot read bundle metadata.");
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Require(process.ExitCode == 0, "Invalid CFBundleExecutable.");
        return output;
    }

    /// <summary>
    /// 将原生错误码和系统说明写入消息，同时保留底层异常供调用方判断。
    /// </summary>
    internal static IOException NativeError(string message, int? code = null)
    {
        var native = new Win32Exception(code ?? Marshal.GetLastPInvokeError());
        return new IOException($"{message}: {native.Message} (os error {native.NativeErrorCode})", native);
    }

    /// <summary>
    /// 调用 Windows CreateFileW，取得用于读取文件身份的受管句柄。
    /// </summary>
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    /// <summary>
    /// 调用 Windows 句柄查询以读取卷号、文件索引及属性。
    /// </summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetFileInformationByHandle(SafeFileHandle handle, out WindowsFileInfo info);
    /// <summary>
    /// 调用 Windows MoveFileExW，由调用方决定替换与写穿标志。
    /// </summary>
    [LibraryImport("kernel32.dll", EntryPoint = "MoveFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int MoveFileEx(string source, string target, uint flags);
    /// <summary>
    /// 读取 Linux 固定布局的 statx 元数据，不依赖 libc 的 stat 结构布局。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out LinuxStatx info);
    /// <summary>
    /// 读取 macOS arm64 的 lstat 布局，查询链接本身的条目身份。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "lstat", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int DarwinLStat(string path, out DarwinStat info);
    /// <summary>
    /// 读取 macOS x64 的 INODE64 lstat 布局，与平台 ABI 保持一致。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "lstat$INODE64", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int DarwinLStat64(string path, out DarwinStat info);
    /// <summary>
    /// 打开 Unix 文件或目录并返回原始描述符，调用方负责包装和关闭。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags);
    /// <summary>
    /// 将 Unix 描述符关联的数据与元数据刷新到存储设备。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(SafeFileHandle file);
    /// <summary>
    /// 调用 Unix rename，在同一文件系统内移动条目或替换记录。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "rename", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Rename(string source, string target);
    /// <summary>
    /// 把打开的空设备复制到指定 Unix 标准描述符，供重启进程继承。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "dup2", SetLastError = true)]
    private static partial int Dup2(SafeFileHandle file, int target);
    /// <summary>
    /// 读取当前 Unix 进程组标识，判断是否需要创建独立会话。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "getpgrp")]
    private static partial int GetProcessGroup();
    /// <summary>
    /// 创建 Unix 会话并脱离父进程组；失败返回 -1。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static partial int SetSession();

    /// <summary>
    /// 映射 BY_HANDLE_FILE_INFORMATION，字段顺序和占位大小必须匹配 Windows ABI。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsFileInfo
    {
        /// <summary>
        /// 文件属性位，用于区分目录与普通条目。
        /// </summary>
        internal uint Attributes;
        /// <summary>
        /// 原生创建、访问、修改时刻的高低位占位，保证后续卷号的字段偏移。
        /// </summary>
        private uint _creationLow, _creationHigh, _accessLow, _accessHigh, _writeLow, _writeHigh;
        /// <summary>
        /// 卷序列号，与文件索引共同组成 Windows 文件身份。
        /// </summary>
        internal uint Volume;
        /// <summary>
        /// 原生文件大小及链接数占位，本实现不使用这些值。
        /// </summary>
        private uint _sizeHigh, _sizeLow, _links;
        /// <summary>
        /// 文件索引的高低 32 位，重命名后仍用于识别同一条目。
        /// </summary>
        internal uint IndexHigh, IndexLow;
    }

    /// <summary>
    /// 映射 Linux 固定 256 字节 statx 结构中本实现需要的字段。
    /// </summary>
    /// <remarks>使用固定 ABI，避免依赖不同 libc 和体系结构下的 stat 布局。</remarks>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        /// <summary>
        /// Unix 文件类型及权限位，类型掩码用于拒绝特殊文件。
        /// </summary>
        [FieldOffset(28)] internal ushort Mode;
        /// <summary>
        /// 文件系统内的 inode 编号，与设备号共同标识条目。
        /// </summary>
        [FieldOffset(32)] internal ulong Inode;
        /// <summary>
        /// 承载条目的主设备号，用于重建 Linux 设备标识。
        /// </summary>
        [FieldOffset(136)] internal uint DeviceMajor;
        /// <summary>
        /// 承载条目的次设备号，用于重建 Linux 设备标识。
        /// </summary>
        [FieldOffset(140)] internal uint DeviceMinor;
    }

    /// <summary>
    /// 映射 Darwin stat 布局中的设备、类型及 inode 字段。
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        /// <summary>
        /// 文件系统设备标识，与 inode 共同标识条目。
        /// </summary>
        [FieldOffset(0)] internal uint Device;
        /// <summary>
        /// Darwin 文件类型及权限位，用于识别常规文件。
        /// </summary>
        [FieldOffset(4)] internal ushort Mode;
        /// <summary>
        /// 设备内的文件编号，在目录移动前后用于身份比对。
        /// </summary>
        [FieldOffset(8)] internal ulong Inode;
    }
}

/// <summary>
/// 补充 C# helper 所需的其他进程身份读取，与 SDK 当前进程身份格式一致。
/// </summary>
internal static partial class DirectoryNative
{
    /// <summary>
    /// 读取 Unix 进程启动标识；进程不存在或已是僵尸时返回 null。
    /// </summary>
    internal static ulong? ProcessToken(int pid)
    {
        if (OperatingSystem.IsLinux())
        {
            string stat;
            try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Require(fields.Length > 19, "Incomplete process record.");
            return fields[0] is "Z" or "X" or "x" ? null : ulong.Parse(fields[19], CultureInfo.InvariantCulture);
        }
        unsafe
        {
            var read = ProcPidInfo(pid, 3, 0, out var info, sizeof(DarwinProcessInfo));
            if (read == 0 && Marshal.GetLastPInvokeError() == 3) return null;
            if (read != sizeof(DarwinProcessInfo)) throw HelperPlatform.NativeError("Cannot inspect parent process");
            // proc_bsdinfo 的第 2 个 uint 为 pbi_status；5 是 zombie。
            if (((uint*)&info)[1] == 5) return null;
            return checked(info.StartSeconds * 1_000_000 + info.StartMicroseconds);
        }
    }
}
