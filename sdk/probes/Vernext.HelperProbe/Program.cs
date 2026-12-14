using System.Diagnostics;
using System.Text.Json;
using Vernext.Directory.Internal;
using IO = System.IO.Directory;

namespace Vernext.HelperProbe;

/// <summary>
/// C# helper 原生验收入口，也兼任持锁、等待、重启和无响应交接的测试子进程。
/// </summary>
internal static partial class Program
{
    /// <summary>
    /// 本轮实际受测 helper 的绝对路径，由 --verify 参数设置。
    /// </summary>
    internal static string Helper = "";
    /// <summary>
    /// 本轮证据根目录；各场景在其 scenarios 子目录内隔离。
    /// </summary>
    internal static string Evidence = "";
    /// <summary>
    /// 当前探针可执行文件路径，用于启动测试子进程或制作重启归档。
    /// </summary>
    internal static string Self => Environment.ProcessPath!;

    /// <summary>
    /// 分派验收或子进程角色，保存检查报告，并把锁冲突和其他失败转换为不同退出码。
    /// </summary>
    private static async Task<int> Main(string[] args)
    {
        try
        {
            switch (args)
            {
                // 同一个独立 native 探针兼任包消费中的无响应 helper，无需另一种编译工具链。
                case ["prepare", "--plan", var preparePlan]:
                    // 仅目录清理夹具使用安装树内的缓存副本。完成真实准备后阻止 SDK 按文件删除副本。
                    var payload = Path.Combine(Path.GetDirectoryName(preparePlan)!, "payload");
                    if (File.Exists(payload))
                    {
                        Transaction.Prepare(preparePlan);
                        File.Move(payload, payload + ".prepared");
                        IO.CreateDirectory(payload);
                    }
                    return 0;
                case ["apply", "--plan", var plan, ..]:
                    File.WriteAllText(Path.Combine(Path.GetDirectoryName(plan)!, "unresponsive.pid"), Environment.ProcessId.ToString());
                    await Task.Delay(Timeout.InfiniteTimeSpan);
                    return 0;
                case ["--wait", var ready, var release]:
                    HelperProtocol.Write(ready, DirectoryNative.CurrentProcess(), HelperJsonContext.Default.DirectoryParent);
                    await WaitUntilAsync(() => File.Exists(release));
                    return 0;
                case ["--hold-lock", var path, var mode, var ready, var release]:
                    using (DirectoryNative.Lock(path, mode == "exclusive"))
                    {
                        Signal(ready, "ready");
                        await WaitUntilAsync(() => File.Exists(release));
                    }
                    return 0;
                case ["--try-lock", var path, var mode]:
                    using (DirectoryNative.Lock(path, mode == "exclusive")) { }
                    return 0;
                case ["--verify", var helper, var evidence]:
                    Helper = Path.GetFullPath(helper);
                    Evidence = Path.GetFullPath(evidence);
                    IO.CreateDirectory(Evidence);
                    var checks = new List<string>();
                    foreach (var (name, check) in Checks())
                    {
                        await check();
                        checks.Add(name);
                        Console.WriteLine($"Passed: {name}");
                    }
                    using (var file = File.Create(Path.Combine(Evidence, "report.json")))
                    using (var report = new Utf8JsonWriter(file, new() { Indented = true }))
                    {
                        report.WriteStartObject();
                        report.WriteNumber("Passed", checks.Count);
                        report.WriteNumber("ConcurrentCommitRounds", 25);
                        report.WriteStartArray("Checks");
                        foreach (var name in checks) report.WriteStringValue(name);
                        report.WriteEndArray();
                        report.WriteEndObject();
                    }
                    InstallPaths.RemoveTree(Path.Combine(Evidence, "scenarios"));
                    return 0;
                case []:
                    // 真实重启后取得安装共享锁，证明 helper 已释放安装独占锁。
                    var install = Path.GetDirectoryName(Self)!;
                    if (OperatingSystem.IsMacOS()) install = Path.GetDirectoryName(Path.GetDirectoryName(install))!;
                    var paths = new InstallPaths(install);
                    using (DirectoryNative.Lock(Path.Combine(paths.State, "install.lock"), false))
                        Signal(Path.Combine(paths.Parent, "restarted.txt"), File.ReadAllText(Path.Combine(install, "version.txt")));
                    return 0;
                default: throw new ArgumentException("Invalid helper probe arguments.");
            }
        }
        catch (DirectoryLockBusyException error) { Console.Error.WriteLine(error.Message); return 4; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    /// <summary>
    /// 检查场景断言；不满足时抛出包含具体诊断的异常。
    /// </summary>
    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    /// <summary>
    /// 先完整写入临时文件再重命名为信号文件，避免读取到未完成内容。
    /// </summary>
    internal static void Signal(string path, string content)
    {
        File.WriteAllText(path + ".tmp", content);
        File.Move(path + ".tmp", path);
    }

    /// <summary>
    /// 等待跨进程信号，子进程提前退出或超过二十秒时报告失败。
    /// </summary>
    internal static async Task WaitUntilAsync(Func<bool> predicate, Child? child = null)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate())
        {
            if (child?.Process.HasExited == true)
                throw new InvalidOperationException($"Probe exited before its signal: {await child.FinishAsync()}");
            Check(timer.Elapsed < TimeSpan.FromSeconds(20), "Timed out waiting for probe signal.");
            await Task.Delay(10);
        }
    }

    /// <summary>
    /// 拥有本次测试子进程及其两路输出；释放时结束仍在运行的进程树。
    /// </summary>
    internal sealed class Child : IDisposable
    {
        /// <summary>
        /// 本次启动的真实进程，用于身份、持锁与退出观察。
        /// </summary>
        internal Process Process { get; }
        /// <summary>
        /// 启动后立即排空标准输出的任务，防止输出管道阻塞子进程。
        /// </summary>
        private readonly Task<string> _output;
        /// <summary>
        /// 与标准输出并行读取的错误输出任务。
        /// </summary>
        private readonly Task<string> _error;

        /// <summary>
        /// 直接启动可执行文件并开始读取两路输出，参数不经过 shell 解析。
        /// </summary>
        internal Child(string executable, params string[] arguments)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            Process = Process.Start(start) ?? throw new IOException("Cannot start probe process.");
            _output = Process.StandardOutput.ReadToEndAsync();
            _error = Process.StandardError.ReadToEndAsync();
        }

        /// <summary>
        /// 在二十五秒内等待退出，返回退出码及合并后的诊断输出。
        /// </summary>
        internal async Task<Result> FinishAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            await Process.WaitForExitAsync(timeout.Token);
            return new(Process.ExitCode, await _output + await _error);
        }

        /// <inheritdoc />
        /// <remarks>结束仍在运行的测试进程树后释放进程句柄。</remarks>
        public void Dispose()
        {
            if (!Process.HasExited) { Process.Kill(entireProcessTree: true); Process.WaitForExit(); }
            Process.Dispose();
        }
    }

    /// <summary>
    /// 一次测试子进程的退出码和诊断输出。
    /// </summary>
    /// <param name="Code">进程退出码。</param>
    /// <param name="Output">标准输出与错误输出的合并文本。</param>
    internal sealed record Result(int Code, string Output)
    {
        /// <summary>
        /// 要求退出码为零，失败时连同进程输出报告。
        /// </summary>
        internal void Success() => Check(Code == 0, $"Process failed with exit {Code}: {Output}");
        /// <summary>
        /// 要求指定失败码；未指定时接受任意非零退出码。
        /// </summary>
        internal void Fails(int? code = null) => Check(code is null ? Code != 0 : Code == code, $"Unexpected exit {Code}: {Output}");
    }

    /// <summary>
    /// 运行并等待一个测试命令，退出或异常时统一释放其进程资源。
    /// </summary>
    internal static async Task<Result> RunAsync(string executable, params string[] arguments)
    {
        using var child = new Child(executable, arguments);
        return await child.FinishAsync();
    }
}
