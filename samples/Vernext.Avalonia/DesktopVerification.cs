using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Vernext.AvaloniaSample;

/// <summary>
/// 通过真实示例窗口和公开 SDK 验证更新、退出协调与运行租约。
/// </summary>
/// <remarks>仅用于隔离的验收目录；业务应用不需要接入这些自动化步骤。</remarks>
internal static class DesktopVerification
{
    /// <summary>
    /// 按当前示例版本或租约模式执行验收，保存截图和可检查的结果文件。
    /// </summary>
    /// <param name="window">已经初始化的真实示例窗口。</param>
    /// <param name="evidence">由验收脚本建立的隔离证据目录。</param>
    /// <param name="token">取消整个验收；方法另设两分钟超时。</param>
    internal static async Task RunAsync(MainWindow window, string evidence, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        token = timeout.Token;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var obsolete = Path.Combine(evidence, OperatingSystem.IsMacOS()
            ? "Vernext.Avalonia.app/Contents/Resources/obsolete.txt" : "app/obsolete.txt");
        // 只有验收驱动读取私有事务文件；业务窗口仍只处理当次交接结果。
        var operationFile = Path.Combine(evidence, "operation.txt");
        var previousOperation = File.Exists(operationFile) ? await File.ReadAllTextAsync(operationFile, token) : null;
        var previousResult = previousOperation is null ? null : ReadOperationResult(previousOperation);
        Require(previousResult?.GetProperty("installation").GetString() != "installed" || MainWindow.CurrentVersion == "2.0.0",
            "Installation completed but the executable still reports the old version; stop instead of updating repeatedly.");
        if (window.IsLeaseVerification)
        {
            await File.WriteAllTextAsync(Path.Combine(evidence, "lease-ready.txt"), Environment.ProcessId.ToString(), token);
            while (!File.Exists(operationFile)) await Task.Delay(50, token);
            var busyOperation = await File.ReadAllTextAsync(operationFile, token);
            while (ReadOperationResult(busyOperation)?.GetProperty("installation").GetString() != "busy") await Task.Delay(50, token);
            Require(File.Exists(obsolete), "Busy installation modified the target.");
            await File.WriteAllTextAsync(Path.Combine(evidence, "busy-passed.txt"), "A second desktop instance prevented installation.", token);
            QueueExit(window);
            return;
        }
        if (MainWindow.CurrentVersion == "2.0.0")
        {
            var installedOperation = previousOperation ?? throw new InvalidOperationException("Missing verification operation.");
            JsonElement? result;
            do
            {
                result = ReadOperationResult(installedOperation);
                if (result?.GetProperty("restart").GetString() == "started") break;
                await Task.Delay(50, token);
            } while (true);
            Require(result.Value.GetProperty("installation").GetString() == "installed", "Installation did not complete.");
            Require(window.SettingsText.Text == "saved after preparation", "Settings were not preserved.");
            Require(File.Exists(obsolete) != OperatingSystem.IsMacOS(), "Unexpected handling of an unlisted file.");
            Require(File.ReadAllText(Path.Combine(window.DataDirectory, "logs", "keep.txt")) == "keep log", "Unlisted log changed.");
            await window.CheckAsync(token);
            Require(window.StatusText.Text == "当前已是最新版本。", "The updated application still selects an update.");
            Capture(window, Path.Combine(evidence, "updated.png"));
            WriteRuntimeInfo(Path.Combine(evidence, "new-runtime.json"));
            await File.WriteAllTextAsync(Path.Combine(evidence, "passed.txt"),
                $"Avalonia {MainWindow.CurrentVersion}; installed; restart=started; {Path.Combine(installedOperation, "helper.log")}", token);
            QueueExit(window);
            return;
        }

        await window.CheckAsync(token);
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(10));
            try { await window.PrepareAsync(cancellation.Token); throw new InvalidOperationException("Preparation ignored cancellation."); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested && !token.IsCancellationRequested) { }
        }
        Require(!window.HasPreparedUpdate, "Cancelled preparation left an actionable handoff.");
        await window.PrepareAsync(token);
        Require(window.HasPreparedUpdate, "Download did not produce a prepared update.");
        var target = Path.Combine(evidence, OperatingSystem.IsMacOS() ? "Vernext.Avalonia.app" : "app");
        var work = OperatingSystem.IsMacOS()
            ? Path.Combine(evidence, $".{Path.GetFileName(target)}.vernext-update")
            : Path.Combine(target, ".vernext");
        var operation = System.IO.Directory.EnumerateDirectories(work)
            .Single(path => File.Exists(Path.Combine(path, "prepared.json")) && !File.Exists(Path.Combine(path, "result.json")));
        window.SettingsText.Text = "saved after preparation";
        window.RestartAfterUpdate.IsChecked = false;
        var denied = window.InstallAsync(token);
        await AnswerAsync(window, false, token);
        await denied;
        Require(!window.ShutdownApproved && window.HasPreparedUpdate && !File.Exists(Path.Combine(operation, "started.json")),
            "Declining shutdown submitted or lost the update.");
        var ordinaryExit = window.ExitAsync(installUpdate: false, token);
        await AnswerAsync(window, false, token);
        await ordinaryExit;
        Require(!window.ShutdownApproved && window.HasPreparedUpdate && File.Exists(Path.Combine(operation, "prepared.json")),
            "Declining ordinary exit discarded the prepared update.");
        window.RestartAfterUpdate.IsChecked = true;
        var settings = window.SettingsPath;
        var attributes = File.GetAttributes(settings);
        try
        {
            File.SetAttributes(settings, attributes | FileAttributes.ReadOnly);
            var saving = window.InstallAsync(token);
            await AnswerAsync(window, true, token);
            try { await saving; throw new InvalidOperationException("Read-only settings unexpectedly saved."); }
            catch (UnauthorizedAccessException) { }
        }
        finally { File.SetAttributes(settings, attributes); }
        Require(!window.ShutdownApproved && window.HasPreparedUpdate && !File.Exists(Path.Combine(operation, "started.json")),
            "Failed business save submitted or lost the update.");
        window.CloseToTray.IsChecked = true;
        window.Close();
        Require(!window.IsVisible && !window.ShutdownApproved, "Close-to-tray exited the application.");
        window.Show();
        Capture(window, Path.Combine(evidence, "prepared.png"));
        // 原子写入本次操作标识，让占用实例与更新后实例观察同一事务，而非按时间猜测最新结果。
        await File.WriteAllTextAsync(operationFile + ".tmp", operation, token);
        File.Move(operationFile + ".tmp", operationFile, overwrite: true);
        WriteRuntimeInfo(Path.Combine(evidence, "old-runtime.json"));
        var installing = window.InstallAsync(token);
        await AnswerAsync(window, true, token);
        await installing;
    }

    /// <summary>
    /// 记录执行当前桌面步骤的应用版本、编译目标、实际运行时及已加载程序集。
    /// </summary>
    private static void WriteRuntimeInfo(string path)
    {
#if NET11_0
        const string targetFramework = "net11.0";
#elif NET10_0
        const string targetFramework = "net10.0";
#elif NET8_0
        const string targetFramework = "net8.0";
#else
#error Unsupported desktop verification target framework.
#endif
        using (var output = File.Create(path + ".tmp"))
        using (var writer = new Utf8JsonWriter(output))
        {
            writer.WriteStartObject();
            writer.WriteString("appVersion", MainWindow.CurrentVersion);
            writer.WriteString("targetFramework", targetFramework);
            writer.WriteString("frameworkDescription", RuntimeInformation.FrameworkDescription);
            writer.WriteString("processPath", Environment.ProcessPath);
            writer.WriteStartArray("loadedAssemblies");
            foreach (var name in AppDomain.CurrentDomain.GetAssemblies().Select(assembly => assembly.GetName().Name)
                         .OrderBy(name => name, StringComparer.Ordinal))
                writer.WriteStringValue(name);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>
    /// 读取本轮指定事务的验收证据，允许 helper 原子替换结果文件。
    /// </summary>
    /// <param name="operation">验收驱动记录的单次操作目录。</param>
    /// <returns>尚未产生结果时为空，否则为独立的 JSON 快照。</returns>
    private static JsonElement? ReadOperationResult(string operation)
    {
        try
        {
            using var stream = new FileStream(Path.Combine(operation, "result.json"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            return document.RootElement.Clone();
        }
        catch (FileNotFoundException) { return null; }
    }

    /// <summary>
    /// 将正常退出排入 UI 队列，让初始化先返回，再自动回答业务保存确认。
    /// </summary>
    private static void QueueExit(MainWindow window)
    {
        window.CloseToTray.IsChecked = false;
        // 初始化操作先返回；随后走同一个业务确认及正常退出入口。
        Dispatcher.UIThread.Post(async () =>
        {
            var exiting = window.RequestExitAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await AnswerAsync(window, true, timeout.Token);
            await exiting;
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// 等待示例的确认对话框出现，再用指定答案关闭它。
    /// </summary>
    private static async Task AnswerAsync(MainWindow owner, bool answer, CancellationToken token)
    {
        while (owner.OwnedWindows.Count == 0) await Task.Delay(25, token);
        owner.OwnedWindows.Single().Close(answer);
    }

    /// <summary>
    /// 将当前窗口渲染为 PNG，保留准备完成或更新后的界面证据。
    /// </summary>
    private static void Capture(Window window, string path)
    {
        using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(window.ClientSize, 1));
        bitmap.Render(window);
        bitmap.Save(path, new PngBitmapEncoderOptions());
    }

    /// <summary>
    /// 断言可观察的验收结果，失败时用具体诊断中止流程。
    /// </summary>
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
