using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Vernext.Directory.Internal;

/// <summary>
/// 封装 SDK 与 C# helper 共同使用的安装租约和父进程身份读取。
/// </summary>
internal static partial class DirectoryNative
{
    /// <summary>
    /// 尝试取得跨进程文件租约；占用时立即报告冲突，返回句柄的生命周期就是租约期限。
    /// </summary>
    /// <param name="path">本地锁文件路径。</param>
    /// <param name="exclusive">应用运行使用共享租约；安装及单次操作协调使用独占租约。</param>
    /// <param name="busyMessage">锁已被占用时返回的上下文诊断。</param>
    /// <param name="existingOnly">仅尝试取得已存在的锁文件，不在扫描时创建所有权记录。</param>
    /// <returns>调用方负责释放的持锁文件流；不得删除或替换其锁文件。</returns>
    /// <remarks>SDK 与 helper 使用相同的锁原语；Unix 使用 flock，与文件区间锁不混用。</remarks>
    internal static FileStream Lock(string path, bool exclusive,
        string busyMessage = "The installation or update state is in use by another process.", bool existingOnly = false)
    {
        DirectoryFiles.RejectLink(path);
        FileStream? stream = null;
        try
        {
            // Unix FileStream 会先按 FileShare 加隐式锁，独占请求不能先共享再升级。
            var share = exclusive && !OperatingSystem.IsWindows() ? FileShare.None : FileShare.ReadWrite | FileShare.Delete;
            stream = new FileStream(path, existingOnly ? FileMode.Open : FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
            int result;
            if (OperatingSystem.IsWindows())
            {
                var overlapped = new NativeOverlapped();
                result = LockFileEx(stream.SafeFileHandle, exclusive ? 3u : 1u, 0, uint.MaxValue, uint.MaxValue,
                    ref overlapped) == 0 ? -1 : 0;
            }
            else
            {
                result = Flock(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), (exclusive ? 2 : 1) | 4);
                GC.KeepAlive(stream);
            }
            // BCL 隐式加锁是尽力而为；显式调用确保不支持加锁等错误不会被忽略。
            if (result != 0)
                throw new IOException("Cannot lock the installation or update state.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            return stream;
        }
        catch (IOException error) when (IsLockConflict(error))
        {
            stream?.Dispose();
            throw new DirectoryLockBusyException(busyMessage, error);
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 只将平台的共享或加锁冲突判定为占用，保留其他 I/O 故障的原始性质。
    /// </summary>
    private static bool IsLockConflict(IOException error)
    {
        var code = error.InnerException is Win32Exception native ? native.NativeErrorCode : error.HResult & 0xffff;
        return OperatingSystem.IsWindows() ? code is 32 or 33 :
            code == (OperatingSystem.IsMacOS() ? 35 : 11) || error.HResult == unchecked((int)0x80070020);
    }

    /// <summary>
    /// 读取当前 PID 及平台启动标识，供 helper 排除 PID 复用后等待原进程退出。
    /// </summary>
    /// <remarks>两种 helper 必须按同一平台单位读取启动标识，单独比较 PID 不足以识别原进程。</remarks>
    internal static DirectoryParent CurrentProcess()
    {
        ulong token;
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.GetCurrentProcess();
            token = checked((ulong)process.StartTime.ToUniversalTime().ToFileTimeUtc());
        }
        else if (OperatingSystem.IsLinux())
        {
            var stat = File.ReadAllText($"/proc/{Environment.ProcessId}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            token = ulong.Parse(fields[19], CultureInfo.InvariantCulture);
        }
        else if (OperatingSystem.IsMacOS())
        {
            unsafe
            {
                var size = sizeof(DarwinProcessInfo);
                if (ProcPidInfo(Environment.ProcessId, 3, 0, out var info, size) != size)
                    throw new IOException("Cannot read the parent process creation identity.",
                        new Win32Exception(Marshal.GetLastPInvokeError()));
                token = checked(info.StartSeconds * 1_000_000 + info.StartMicroseconds);
            }
        }
        else throw new PlatformNotSupportedException("Directory updates support Windows, Linux and macOS.");
        return new DirectoryParent(checked((uint)Environment.ProcessId), token);
    }

    /// <summary>
    /// 调用 Windows 区间锁 API；非零表示成功，错误通过最后平台错误码读取。
    /// </summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int LockFileEx(SafeFileHandle file, uint flags, uint reserved, uint lengthLow,
        uint lengthHigh, ref NativeOverlapped overlapped);

    /// <summary>
    /// 调用 Unix flock 取得共享或独占文件锁；操作值包含非阻塞标志。
    /// </summary>
    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int file, int operation);

    /// <summary>
    /// 读取 Darwin 进程信息；返回实际填充的字节数以验证 ABI 布局。
    /// </summary>
    [LibraryImport("/usr/lib/libproc.dylib", EntryPoint = "proc_pidinfo", SetLastError = true)]
    private static partial int ProcPidInfo(int pid, int flavor, ulong argument, out DarwinProcessInfo buffer, int size);

    /// <summary>
    /// 映射 Darwin proc_bsdinfo 的原生布局，保留启动时刻之前的固定字段空间。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DarwinProcessInfo
    {
        /// <summary>
        /// 原生结构的 12 个头部整数，占位以保持后续字段偏移。
        /// </summary>
        private fixed uint _header[12];
        /// <summary>
        /// 原生进程名称及命令名区域，长度必须匹配平台 ABI。
        /// </summary>
        private fixed byte _names[48];
        /// <summary>
        /// 启动时间之前的原生详情字段，占位保持结构对齐。
        /// </summary>
        private fixed uint _details[6];
        /// <summary>
        /// 进程启动时刻的秒部分，与微秒部分组合成跨进程身份。
        /// </summary>
        internal ulong StartSeconds;
        /// <summary>
        /// 进程启动时刻的微秒部分，用于区分重复分配的 PID。
        /// </summary>
        internal ulong StartMicroseconds;
    }
}

/// <summary>
/// 表示安装或操作租约被占用；仅由实际加锁边界产生，避免混淆普通 I/O 失败。
/// </summary>
/// <param name="message">描述被占用资源的诊断。</param>
/// <param name="inner">实际获取锁时产生的原始异常。</param>
internal sealed class DirectoryLockBusyException(string message, Exception inner) : IOException(message, inner);
