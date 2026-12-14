using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Vernext.Publisher;

/// <summary>
/// 一次成功构建的独立输出及其实际发布身份，不指向项目中可能残留旧文件的 bin 目录。
/// </summary>
/// <param name="Directory">本次独立发布输出的绝对目录。</param>
/// <param name="Version">从发布属性和入口核对的实际版本。</param>
/// <param name="Rid">本次构建的运行时标识。</param>
/// <param name="Entry">发布目录内的独立应用入口文件名。</param>
internal sealed record BuildOutput(string Directory, string Version, string Rid, string Entry);

/// <summary>
/// 调用项目原有 .NET 发布流程并制作完整归档；不负责服务端版本和发布状态。
/// </summary>
internal static class PublisherBuild
{
    /// <summary>
    /// 当前用户的独立构建和归档工作目录；每次操作在其中创建新的子目录。
    /// </summary>
    internal static string RunsRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vernext", "Publisher", "runs");

    /// <summary>
    /// 用同一组发布属性读取版本和执行构建，返回本次专属输出；失败时不提供可上传产物。
    /// </summary>
    internal static async Task<BuildOutput> PublishAsync(string project, string profile, string configuration, string rid, Action<string> log, CancellationToken token)
    {
        ValidatePackagingTarget(rid);
        project = Path.GetFullPath(project);
        if (!File.Exists(project) || Path.GetExtension(project) != ".csproj") throw new InvalidOperationException("请选择 .csproj 项目。");
        var workingDirectory = Path.GetDirectoryName(project)!;
        var settings = new List<string> { "-p:Configuration=" + configuration, "-p:RuntimeIdentifier=" + rid };
        // SDK 会把 PublishProfile 当作配置名称；绝对路径必须使用 PublishProfileFullPath 才会导入。
        if (!string.IsNullOrWhiteSpace(profile)) settings.Add((Path.IsPathFullyQualified(profile) ? "-p:PublishProfileFullPath=" : "-p:PublishProfile=") + profile);
        var properties = await RunAsync(["msbuild", project, .. settings, "-getProperty:AssemblyName,Version,InformationalVersion,RuntimeIdentifier,TargetFramework,TargetFrameworks,UseAppHost,PublishProfileImported,NETCoreSdkVersion"], workingDirectory, log, token);
        var start = properties.IndexOf('{');
        if (start < 0) throw new InvalidOperationException("无法读取项目发布属性，请查看构建日志。");
        using var document = JsonDocument.Parse(properties[start..]);
        var values = document.RootElement.GetProperty("Properties");
        var framework = values.GetProperty("TargetFramework").GetString();
        log($"项目目录 {workingDirectory}，SDK {values.GetProperty("NETCoreSdkVersion").GetString()}，TFM {framework}，RID {values.GetProperty("RuntimeIdentifier").GetString()}");
        if (!string.IsNullOrWhiteSpace(profile) && values.GetProperty("PublishProfileImported").GetString() != "true")
            throw new InvalidOperationException("未找到发布配置，请选择项目中的配置名称或现有 .pubxml 的完整路径。");
        if (string.IsNullOrWhiteSpace(framework))
            throw new InvalidOperationException("多目标项目需要在发布配置中选定 TargetFramework。");
        var version = values.GetProperty("InformationalVersion").GetString();
        if (string.IsNullOrWhiteSpace(version)) version = values.GetProperty("Version").GetString();
        _ = UpdateVersion.Compare(version!, version!);
        // 中间文件与发布目录都按运行隔离，避免旧输出混入归档，也不清理用户项目的构建目录。
        var run = Path.Combine(RunsRoot, Guid.NewGuid().ToString("N"));
        var output = Path.Combine(run, "publish");
        System.IO.Directory.CreateDirectory(output);
        await RunAsync(["publish", project, .. settings, "--artifacts-path", Path.Combine(run, "build"), "-o", output], workingDirectory, log, token);
        var name = values.GetProperty("AssemblyName").GetString()!;
        var entry = name + (rid.StartsWith("win-", StringComparison.Ordinal) ? ".exe" : "");
        if (!File.Exists(Path.Combine(output, entry)))
            throw new InvalidOperationException("发布目录没有独立应用入口，请检查项目的 UseAppHost 与发布配置。");
        if (rid.StartsWith("win-", StringComparison.Ordinal))
        {
            var actual = FileVersionInfo.GetVersionInfo(Path.Combine(output, entry)).ProductVersion;
            if (string.IsNullOrWhiteSpace(actual) || UpdateVersion.Compare(actual, version!) != 0)
                throw new InvalidOperationException("发布入口实际版本与本次项目版本不一致。");
            version = actual;
        }
        return new BuildOutput(output, version!, rid, entry);
    }

    /// <summary>
    /// 从已有发布目录生成 ZIP；不修改源目录。
    /// </summary>
    /// <remarks>此打包器不保留链接。需要 Unix 权限或链接布局时，上传对应平台制作的最终归档。</remarks>
    internal static async Task<string> ArchiveAsync(string directory, string rid, Action<string> log, CancellationToken token)
    {
        ValidatePackagingTarget(rid);
        directory = Path.GetFullPath(directory);
        if (!System.IO.Directory.Exists(directory)) throw new DirectoryNotFoundException("发布目录不存在。");
        var run = Path.Combine(RunsRoot, Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(run);
        var archivePath = Path.Combine(run, "update.zip");
        try
        {
            // ZIP 压缩含同步 CPU 工作，从 WPF 线程移开；取消时关闭归档后由外层删除不完整文件。
            await Task.Run(async () =>
            {
                await using var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
                foreach (var path in Enumerate(directory, root: true))
                {
                    token.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
                    var entry = archive.CreateEntry(relative, CompressionLevel.Optimal);
                    await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                    await using var destination = entry.Open();
                    await input.CopyToAsync(destination, token);
                }
            }, token);
            log("归档完成：" + archivePath);
            return archivePath;
        }
        catch { File.Delete(archivePath); throw; }
    }

    /// <summary>
    /// Windows 本地打包只生成 Windows 归档；Unix 的权限和链接由对应平台制作的最终归档保留。
    /// </summary>
    internal static void ValidatePackagingTarget(string rid)
    {
        if (rid is not ("win-x64" or "win-x86" or "win-arm64"))
            throw new InvalidOperationException("本机项目和目录只制作 Windows 归档；Linux/macOS 请选择对应平台制作的已有 ZIP/tar.gz。");
    }

    /// <summary>
    /// 递归枚举待打包的普通文件，遇到链接或重解析点即拒绝打包。
    /// </summary>
    private static IEnumerable<string> Enumerate(string directory, bool root = false)
    {
        foreach (var path in System.IO.Directory.EnumerateFileSystemEntries(directory))
        {
            if (root && Path.GetFileName(path).Equals(".vernext", StringComparison.OrdinalIgnoreCase)) continue;
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("ZIP 打包不接受链接，请上传对应平台制作的最终归档。");
            if ((attributes & FileAttributes.Directory) != 0)
                foreach (var file in Enumerate(path)) yield return file;
            else yield return path;
        }
    }

    /// <summary>
    /// 启动 dotnet CLI，同时读取两路输出；取消时结束并等待本次子进程树收尾。
    /// </summary>
    /// <param name="arguments">逐项传递给 dotnet 的参数，不经 shell 解析。</param>
    /// <param name="workingDirectory">目标项目所在目录，用于解析其 SDK。</param>
    /// <param name="log">接收标准输出和错误输出中的每一行。</param>
    /// <param name="token">取消本次命令和其子进程。</param>
    /// <returns>标准输出文本，供调用方解析 MSBuild 属性。</returns>
    internal static async Task<string> RunAsync(IReadOnlyList<string> arguments, string workingDirectory, Action<string> log, CancellationToken token)
    {
        // dotnet 的重定向输出使用 UTF-8；WPF 进程默认控制台编码可能不同，不能据此解码构建日志。
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        // 清除父进程的 SDK 覆写，让子进程使用目标项目选定的 SDK，并保留用户扩展目录的导入。
        start.Environment.Remove("MSBuildSDKsPath");
        start.Environment.Remove("MSBuildExtensionsPath");
        start.Environment.Remove("MSBUILD_EXE_PATH");
        start.Environment.Remove("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 dotnet CLI。");
        var output = new StringBuilder();
        // 两路管道都输出到日志；仅捕获 stdout，避免 stderr 混入 MSBuild 属性 JSON。
        async Task ReadAsync(StreamReader reader, bool capture)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (capture) output.AppendLine(line);
                log(line);
            }
        }
        var stdout = ReadAsync(process.StandardOutput, true);
        // 同时消费两条管道，避免子进程因其中一条缓冲区写满而无法退出。
        // 只将 stdout 返回给属性 JSON 解析，stderr 仍显示在构建日志里。
        var stderr = ReadAsync(process.StandardError, false);
        try { await process.WaitForExitAsync(token); }
        catch (OperationCanceledException)
        {
            // 只结束本次创建的构建进程树；等进程和日志读取收尾后，UI 才允许下一次操作。
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
            throw;
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0) throw new InvalidOperationException("构建失败，退出码 " + process.ExitCode + "。本次产物不会上传。");
        return output.ToString();
    }
}
