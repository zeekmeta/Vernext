using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Vernext.Directory;

namespace Vernext.AvaloniaSample;

/// <summary>
/// 演示检查、下载准备和确认退出后安装，并展示托盘与多实例运行保护的接入。
/// </summary>
/// <remarks>应用负责保存业务配置和批准退出；SDK 负责更新文件与 helper 交接。</remarks>
internal sealed partial class MainWindow : Window
{
    /// <summary>
    /// 由 Avalonia 提供的桌面生命周期，用于业务确认完成后的显式退出。
    /// </summary>
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    /// <summary>
    /// 启动时收到的示例和验收参数，重启时原样传给新进程。
    /// </summary>
    private readonly string[] _arguments;
    /// <summary>
    /// 当前更新源对应的管理器，由窗口在更换来源或退出时释放。
    /// </summary>
    private UpdateManager? _updater;
    /// <summary>
    /// 负责目标目录、运行租约和更新交接的执行器。
    /// </summary>
    private DirectoryUpdateExecutor? _executor;
    /// <summary>
    /// 应用运行期间持有的目录租约，退出时释放以允许 helper 安装。
    /// </summary>
    private IDisposable? _running;
    /// <summary>
    /// 是否已取得运行租约；此后才能读取业务数据并允许常规更新操作。
    /// </summary>
    private bool _initialized;
    /// <summary>
    /// 窗口拥有的托盘图标，应用退出时释放。
    /// </summary>
    private TrayIcon? _tray;
    /// <summary>
    /// 当前可取消操作；非空时禁止并发发起其他窗口操作。
    /// </summary>
    private CancellationTokenSource? _operation;
    /// <summary>
    /// 最近一次检查选中的更新，供后续下载准备使用。
    /// </summary>
    private UpdateCandidate? _candidate;
    /// <summary>
    /// 已准备但尚未提交的更新；放弃时释放，提交时转移到局部作用域。
    /// </summary>
    private IUpdateHandoff? _handoff;
    /// <summary>
    /// 最近写入的示例错误日志路径，用于打开日志按钮。
    /// </summary>
    private string? _logPath;
    /// <summary>
    /// 是否正在提交更新；该阶段禁用窗口取消按钮。
    /// </summary>
    private bool _committing;

    /// <summary>
    /// 从示例程序集取得三段版本号，供界面和验收识别正在运行的版本。
    /// </summary>
    internal static string CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
    /// <summary>
    /// 业务收尾已完成，可以退出而不再重复弹出保存确认。
    /// </summary>
    internal bool ShutdownApproved { get; private set; }
    /// <summary>
    /// 当前是否仍持有可提交或放弃的更新交接对象。
    /// </summary>
    internal bool HasPreparedUpdate => _handoff is not null;
    /// <summary>
    /// 是否按验收参数仅持有运行租约，以验证第二个实例阻止安装。
    /// </summary>
    internal bool IsLeaseVerification => _arguments.Contains("--hold-lease");

    /// <summary>
    /// 创建示例窗口，接入启动、关闭到托盘和显式退出行为。
    /// </summary>
    /// <param name="desktop">当前桌面应用的生命周期。</param>
    /// <param name="arguments">更新源、目标目录和验收模式等启动参数。</param>
    public MainWindow(IClassicDesktopStyleApplicationLifetime desktop, string[] arguments)
    {
        InitializeComponent();
        _desktop = desktop;
        _arguments = arguments;
        VersionText.Text = $"当前版本 {CurrentVersion}";
        FeedAddress.Text = Argument("--feed") ?? "http://127.0.0.1:8765/update.json";
        Opened += async (_, _) => await RunAsync(StartAsync);
        Closing += (_, e) =>
        {
            if (ShutdownApproved) return;
            e.Cancel = true;
            if (CloseToTray.IsChecked == true && _tray is not null) Hide();
            else if (_operation is not null) StatusText.Text = "请先取消或完成当前操作，再退出应用。";
            else _ = RequestExitAsync();
        };
        UpdateButtons();
    }

    /// <summary>
    /// 读取指定命令行选项后紧邻的值；选项或值不存在时返回空。
    /// </summary>
    private string? Argument(string name)
    {
        var index = Array.IndexOf(_arguments, name);
        return index >= 0 && index + 1 < _arguments.Length ? _arguments[index + 1] : null;
    }

    /// <summary>
    /// 创建目录执行器并取得运行租约，然后读取业务设置、创建托盘并按需执行验收。
    /// </summary>
    private async Task StartAsync(CancellationToken token)
    {
        _executor = new DirectoryUpdateExecutor(new UpdateOptions
        {
            TargetDirectory = Argument("--target"),
            RestartEntryPoint = Argument("--entry"),
            RestartArguments = _arguments,
            PreservePaths = OperatingSystem.IsMacOS() ? [] : ["settings.txt"]
        });
        // 示例验证多实例运行保护，在读取业务文件前取得租约并保持到应用退出。
        _running = _executor.AcquireApplicationLock();
        _initialized = true;
        // 初始化完成后再读取业务文件；macOS 示例数据放在 bundle 外。
        SettingsText.Text = File.Exists(SettingsPath) ? await File.ReadAllTextAsync(SettingsPath, token) : "我的本地设置";
        CreateTray();
        StatusText.Text = "可以检查更新。";
        if (Argument("--verify") is { } evidence)
            await DesktopVerification.RunAsync(this, evidence, token);
    }

    /// <summary>
    /// 示例业务数据目录；macOS 默认放在 bundle 外，其他平台默认随目标目录保存。
    /// </summary>
    internal string DataDirectory => Argument("--data") ?? (OperatingSystem.IsMacOS()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vernext.Avalonia")
        : Argument("--target") ?? AppContext.BaseDirectory);
    /// <summary>
    /// 示例业务设置文件；用于展示准备更新之后保存的数据仍可保留。
    /// </summary>
    internal string SettingsPath => Path.Combine(DataDirectory, "settings.txt");

    /// <summary>
    /// 放弃此前准备的更新，按当前地址重新建立静态来源或 Server 管理器并显示检查结果。
    /// </summary>
    internal async Task CheckAsync(CancellationToken token)
    {
        await DiscardAsync();
        _candidate = null;
        StatusText.Text = "正在检查更新…";
        _updater?.Dispose();
        var address = new Uri(FeedAddress.Text ?? "");
        // Server 的公钥来自应用启动配置，不从待验证的检查响应中获取。
        var appId = Argument("--app");
        var publicKeyPath = Argument("--public-key");
        var channel = Argument("--channel");
        _updater = appId is not null || publicKeyPath is not null || channel is not null
            ? UpdateManager.Create(new UpdateOptions
            {
                ServiceAddress = address,
                ApplicationId = appId,
                PublicKeyPem = publicKeyPath is null ? null : await File.ReadAllTextAsync(publicKeyPath, token),
                Channel = channel ?? "stable"
            }, executor: _executor)
            : UpdateManager.Create(address, executor: _executor);
        var result = await _updater!.CheckAsync(token);
        _candidate = result.Update;
        StatusText.Text = result.Status switch
        {
            UpdateCheckStatus.NoRelease => "该目标暂无发布。",
            UpdateCheckStatus.Current => "当前已是最新版本。",
            UpdateCheckStatus.InstalledNewer => $"本机版本高于渠道最新发布 {result.Latest!.Version}，不自动降级。",
            _ => $"发现版本 {_candidate!.Version}。"
        };
        NotesText.Text = result.Latest?.ReleaseNotes ?? "没有更新说明。";
    }

    /// <summary>
    /// 下载并准备当前候选，保存交接对象；完成后停止接收排队中的进度回调。
    /// </summary>
    internal async Task PrepareAsync(CancellationToken token)
    {
        var candidate = _candidate ?? throw new InvalidOperationException("Check for an update first.");
        await DiscardAsync();
        var receivingProgress = true;
        var progress = new Progress<UpdateProgress>(value =>
        {
            if (!receivingProgress) return;
            ProgressBar.IsIndeterminate = value.TotalBytes is null;
            ProgressBar.Value = value.TotalBytes is > 0 ? value.CompletedBytes * 100d / value.TotalBytes.Value : 0;
            StatusText.Text = value.Stage switch
            {
                UpdateProgressStage.Downloading => "正在下载更新包…",
                UpdateProgressStage.Verifying => "正在校验更新包…",
                _ => "正在准备更新…"
            };
        });
        try
        {
            _handoff = await _updater!.DownloadAndPrepareAsync(candidate, progress, token);
        }
        finally { receivingProgress = false; }
        ProgressBar.IsIndeterminate = false;
        ProgressBar.Value = 100;
        StatusText.Text = "更新已准备好，可以继续使用应用或选择安装。";
    }

    /// <summary>
    /// 先完成业务确认和设置保存，再提交更新；收到 Started 后批准应用正常退出。
    /// </summary>
    /// <remarks>用户拒绝或保存失败时保留已准备更新；开始提交后不再重复业务确认。</remarks>
    internal Task InstallAsync(CancellationToken token) => ExitAsync(installUpdate: true, token);

    /// <summary>
    /// 普通退出与更新退出共用的业务收尾；确认通过后才释放准备结果或转交提交作用域。
    /// </summary>
    /// <param name="installUpdate">是否安装已经准备的更新；普通退出仅放弃准备结果。</param>
    /// <param name="token">取消业务保存或尚未开始交接的操作。</param>
    internal async Task ExitAsync(bool installUpdate, CancellationToken token)
    {
        if (installUpdate && _handoff is null) return;
        Show();
        var restart = installUpdate && RestartAfterUpdate.IsChecked == true;
        var title = installUpdate ? (restart ? "更新并重启？" : "退出并安装更新？") : "退出应用？";
        if (_initialized && !await ConfirmAndSaveAsync(title, token)) return;
        // 所有可否决的业务确认在提交前完成；交接成功后的退出不再重复确认。
        if (installUpdate)
        {
            _committing = true;
            UpdateButtons();
            var handoff = _handoff!;
            _handoff = null;
            try
            {
                await using (handoff)
                {
                    var result = await handoff.CommitAsync(restart, token);
                    if (result.Status != UpdateResultStatus.Started)
                        throw new IOException(result.Diagnostic ?? $"Handoff returned {result.Status}.");
                }
            }
            finally { _committing = false; }
        }
        else await DiscardAsync();
        ShutdownApproved = true;
        _desktop.Shutdown();
    }

    /// <summary>
    /// 展示可否决的退出确认，仅在用户同意后保存业务设置。
    /// </summary>
    /// <param name="title">对话框标题，用于区分普通退出和更新重启。</param>
    /// <param name="token">确认通过后，取消设置文件的写入。</param>
    /// <returns>用户同意且保存成功时返回 true，拒绝时返回 false；保存错误继续抛出。</returns>
    private async Task<bool> ConfirmAndSaveAsync(string title, CancellationToken token)
    {
        var accept = new Button { Content = "保存并继续" };
        var cancel = new Button { Content = "取消" };
        var dialog = new Window
        {
            Title = title, Width = 380, Height = 180, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 18,
                Children =
                {
                    new TextBlock { Text = "保存本地配置后退出应用。" },
                    new StackPanel { Orientation = global::Avalonia.Layout.Orientation.Horizontal, Spacing = 12, Children = { accept, cancel } }
                }
            }
        };
        accept.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        if (!await dialog.ShowDialog<bool>(this)) return false;
        token.ThrowIfCancellationRequested();
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        await File.WriteAllTextAsync(SettingsPath, SettingsText.Text ?? "", token);
        return true;
    }

    /// <summary>
    /// 按统一窗口操作流程完成业务保存、放弃未提交更新，然后正常退出。
    /// </summary>
    internal Task RequestExitAsync() => RunAsync(token => ExitAsync(installUpdate: false, token));

    /// <summary>
    /// 清除并释放未提交的交接对象，放弃对应的准备结果。
    /// </summary>
    private async Task DiscardAsync()
    {
        if (_handoff is { } handoff) { _handoff = null; await handoff.DisposeAsync(); }
    }

    /// <summary>
    /// 串行执行窗口操作，统一处理取消、用户提示和诊断日志，并在收尾后恢复按钮状态。
    /// </summary>
    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_operation is not null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        UpdateButtons();
        try { await action(operation.Token); }
        catch (OperationCanceledException) { StatusText.Text = "已取消，可以重新操作。"; }
        catch (Exception error)
        {
            StatusText.Text = error switch
            {
                HttpRequestException => "无法连接更新源，请检查地址和网络后重试。",
                CryptographicException => "更新签名验证失败，请检查发布文件。",
                UnauthorizedAccessException => "无法保存配置或写入更新目录，请检查文件权限。",
                InvalidDataException => "更新文件不符合要求，请重新下载或查看日志。",
                _ => "操作未完成，请查看日志后重试。"
            };
            try
            {
                // 应用自己的异常使用普通文本记录；安装日志仍由 helper 维护。
                var logDirectory = Path.Combine(DataDirectory, "logs");
                System.IO.Directory.CreateDirectory(logDirectory);
                var path = Path.Combine(logDirectory, "sample.log");
                await File.AppendAllTextAsync(path, $"{DateTimeOffset.UtcNow:O} {error}\n");
                _logPath = path;
                LogButton.IsEnabled = true;
            }
            catch (Exception loggingError) when (loggingError is IOException or UnauthorizedAccessException)
            {
                Trace.TraceError("{0}\nCannot write sample log: {1}", error, loggingError);
                StatusText.Text += " 诊断日志也无法写入。";
            }
            if (Argument("--verify") is { } evidence)
            {
                await File.WriteAllTextAsync(Path.Combine(evidence, "failed.txt"), error.ToString());
                ShutdownApproved = true;
                _desktop.Shutdown(1);
            }
        }
        finally
        {
            _operation = null;
            ProgressBar.IsIndeterminate = false;
            UpdateButtons();
        }
    }

    /// <summary>
    /// 根据初始化、操作、准备和提交状态更新控件可用性。
    /// </summary>
    private void UpdateButtons()
    {
        var available = _operation is null && _initialized;
        FeedAddress.IsEnabled = available;
        CloseToTray.IsEnabled = _tray is not null;
        CheckButton.IsEnabled = available;
        DownloadButton.IsEnabled = available && _candidate is not null;
        InstallButton.IsEnabled = available && _handoff is not null;
        RestartAfterUpdate.IsEnabled = available;
        CancelButton.IsEnabled = !_committing && (_operation is not null || _handoff is not null);
        LogButton.IsEnabled = _logPath is not null;
    }

    /// <summary>
    /// 创建窗口拥有的托盘图标和菜单，使托盘退出复用同一业务收尾流程。
    /// </summary>
    private void CreateTray()
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(32, 32));
        using (var drawing = bitmap.CreateDrawingContext())
        {
            drawing.FillRectangle(Brushes.Teal, new Rect(0, 0, 32, 32));
            drawing.DrawLine(new Pen(Brushes.White, 3), new Point(8, 9), new Point(16, 24));
            drawing.DrawLine(new Pen(Brushes.White, 3), new Point(16, 24), new Point(24, 9));
        }
        var show = new NativeMenuItem("显示窗口");
        show.Click += (_, _) => { Show(); Activate(); };
        var exit = new NativeMenuItem("退出应用");
        exit.Click += async (_, _) => await RequestExitAsync();
        _tray = new TrayIcon { Icon = new WindowIcon(bitmap), ToolTipText = "Vernext 更新示例", Menu = new NativeMenu { Items = { show, exit } } };
        _tray.Clicked += (_, _) => { Show(); Activate(); };
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { _tray });
    }

    /// <summary>
    /// 应用退出时释放托盘、管理器和运行租约，使外部 helper 可以继续安装。
    /// </summary>
    internal void ReleaseResources()
    {
        _tray?.Dispose();
        _updater?.Dispose();
        _running?.Dispose();
    }

    /// <summary>
    /// 从检查按钮进入统一操作流程，刷新更新候选。
    /// </summary>
    private async void OnCheck(object? sender, RoutedEventArgs e) => await RunAsync(CheckAsync);
    /// <summary>
    /// 从下载按钮进入统一操作流程，获取并准备更新。
    /// </summary>
    private async void OnDownload(object? sender, RoutedEventArgs e) => await RunAsync(PrepareAsync);
    /// <summary>
    /// 从安装按钮进入统一操作流程，确认保存后提交更新。
    /// </summary>
    private async void OnInstall(object? sender, RoutedEventArgs e) => await RunAsync(InstallAsync);
    /// <summary>
    /// 取消进行中的操作；没有进行中操作时放弃已准备的更新。
    /// </summary>
    private async void OnCancel(object? sender, RoutedEventArgs e)
    {
        if (_operation is not null) _operation.Cancel();
        else await RunAsync(async _ => { await DiscardAsync(); StatusText.Text = "已放弃准备好的更新。"; ProgressBar.Value = 0; });
    }
    /// <summary>
    /// 使用系统关联程序打开最近一次示例错误日志。
    /// </summary>
    private async void OnLog(object? sender, RoutedEventArgs e) => await RunAsync(_ =>
    {
        if (_logPath is not null) Process.Start(new ProcessStartInfo(_logPath) { UseShellExecute = true });
        return Task.CompletedTask;
    });
    /// <summary>
    /// 从退出按钮调用与系统和托盘退出相同的业务确认入口。
    /// </summary>
    private async void OnExit(object? sender, RoutedEventArgs e) => await RequestExitAsync();
}
