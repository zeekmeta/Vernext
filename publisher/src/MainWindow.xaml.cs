using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vernext.Publisher.Api;

namespace Vernext.Publisher;

/// <summary>
/// 组织一次“编译/选择产物 → 上传草稿 → 确认发布”的窗口交互。
/// </summary>
/// <remarks>
/// 编译与打包交给 PublisherBuild，版本规则交给 Server。本窗口只保存当前操作与用户选择，
/// 通过 RunAsync 串行执行长操作，避免输入变化后把旧构建上传到新的应用或版本。
/// </remarks>
internal partial class MainWindow : Window
{
    /// <summary>
    /// 上次使用的服务器、发布目标和构建选项，不包含发布令牌。
    /// </summary>
    /// <param name="Server">上次填写的服务器地址。</param>
    /// <param name="AppId">上次选择的应用标识。</param>
    /// <param name="Channel">上次选择的发布渠道。</param>
    /// <param name="Path">项目、发布目录或最终归档的输入路径。</param>
    /// <param name="Kind">界面输入类型索引：项目、目录或归档。</param>
    /// <param name="Profile">项目已有的发布配置名称。</param>
    /// <param name="Configuration">MSBuild 构建配置。</param>
    /// <param name="Rid">目标平台的运行时标识。</param>
    private sealed record Preferences(string Server, string? AppId, string? Channel, string Path, int Kind, string Profile, string Configuration, string Rid);
    /// <summary>
    /// 当前用户的偏好设置路径，与 Windows 凭据存储分开。
    /// </summary>
    private readonly string _settingsPath;
    /// <summary>
    /// 已验证的远端连接；地址与 API 共同拥有，切换失败时保持为空。
    /// </summary>
    private PublisherConnection? _connection;
    /// <summary>
    /// 当前长操作的取消源；非空时阻止启动另一项操作或直接关闭窗口。
    /// </summary>
    private CancellationTokenSource? _operation;
    /// <summary>
    /// 本地待发归档、本次远端上传目标及已核对的发布快照。
    /// </summary>
    private readonly PublishingSession _session = new();
    /// <summary>
    /// 最近一次成功构建的产物及其实际版本和平台。
    /// </summary>
    private BuildOutput? _built;
    /// <summary>
    /// 最近载入或保存的偏好，用于恢复应用、渠道和构建选择。
    /// </summary>
    private Preferences? _preferences;

    /// <summary>
    /// 创建发布窗口，恢复非敏感选项和本机凭据，并接入操作取消与资源释放。
    /// </summary>
    public MainWindow() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vernext", "Publisher", "settings.json")) { }

    /// <summary>
    /// 使用指定的本机偏好文件创建窗口，隔离验证不接触个人配置。
    /// </summary>
    internal MainWindow(string settingsPath)
    {
        _settingsPath = settingsPath;
        InitializeComponent();
        try
        {
            if (File.Exists(_settingsPath))
            {
                _preferences = JsonSerializer.Deserialize<Preferences>(File.ReadAllText(_settingsPath));
                if (_preferences is { } saved)
                {
                    ServerAddress.Text = saved.Server; InputPath.Text = saved.Path; InputKind.SelectedIndex = saved.Kind;
                    PublishProfile.Text = saved.Profile; Configuration.Text = saved.Configuration; Rid.Text = saved.Rid;
                    PublishToken.Password = CredentialStore.Read(saved.Server) ?? "";
                }
            }
        }
        catch (Exception error) { Status.Text = "未恢复上次配置：" + error.Message; }
        Closing += (_, eventArgs) =>
        {
            // 取消需要等待构建子进程或上传请求收尾，不能关闭窗口后遗留继续工作的操作。
            if (_operation is null) return;
            eventArgs.Cancel = true;
            _operation.Cancel();
            Status.Text = "正在取消当前操作，完成后可关闭窗口。";
        };
        ServerAddress.TextChanged += (_, _) => Disconnect();
        PublishToken.PasswordChanged += (_, _) => Disconnect();
        Channels.SelectionChanged += (_, _) => { UpdateTarget(); UpdateButtons(); };
        InputKind.SelectionChanged += (_, _) => InputChanged();
        InputPath.TextChanged += (_, _) => InputChanged();
        PublishProfile.TextChanged += (_, _) => InputChanged();
        Configuration.TextChanged += (_, _) => InputChanged();
        ReleaseVersion.TextChanged += (_, _) => ClearUpload();
        // 目标平台可选也可手输，两种路径都以最终 Text 变化为准。
        var ridText = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(ComboBox.TextProperty, typeof(ComboBox));
        EventHandler ridChanged = (_, _) => InputChanged();
        ridText.AddValueChanged(Rid, ridChanged);
        Closed += (_, _) =>
        {
            ridText.RemoveValueChanged(Rid, ridChanged);
            _connection?.Dispose();
        };
        UpdateButtons();
    }

    /// <summary>
    /// 当前选中的服务端应用；尚未连接或选择时为空。
    /// </summary>
    private AppView? SelectedApp => Applications.SelectedItem as AppView;
    /// <summary>
    /// 当前选中的发布渠道；尚未选择时默认使用 stable。
    /// </summary>
    private string SelectedChannel => Channels.SelectedItem as string ?? "stable";

    /// <summary>
    /// 连接信息变更时立即撤销旧目标，本机已打包的归档仍可复用。
    /// </summary>
    private void Disconnect()
    {
        _connection?.Dispose();
        _connection = null;
        Applications.ItemsSource = null;
        Channels.ItemsSource = null;
        _session.ClearTarget();
        ReleaseSummary.Text = "尚未上传草稿。";
        UpdateTarget();
        UpdateButtons();
    }

    /// <summary>
    /// 验证服务器地址并加载可管理的应用，连接成功后保存用户选择的凭据策略。
    /// </summary>
    private async void Connect(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        Disconnect();
        var uri = new Uri(ServerAddress.Text.Trim().TrimEnd('/') + "/");
        if (uri.Scheme is not ("http" or "https") || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("服务器地址需要不含查询参数的 HTTP 或 HTTPS 基地址。");
        var (connection, apps) = await PublisherConnection.ConnectAsync(uri, PublishToken.Password.Trim(), token);
        SetConnection(connection, apps);
        Status.Text = "已连接。上传和发布目标：" + connection.Address;
        try
        {
            if (RememberToken.IsChecked == true) CredentialStore.Save(uri.AbsoluteUri, PublishToken.Password.Trim());
            else CredentialStore.Delete(uri.AbsoluteUri);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            Status.Text += " 本机凭据设置未更新。";
            Log(error.Message);
        }
        SavePreferences();
    });

    /// <summary>
    /// 将已验证的连接及其应用列表交给窗口，优先恢复上次选中的应用。
    /// </summary>
    internal void SetConnection(PublisherConnection connection, ICollection<AppView> apps)
    {
        Disconnect();
        _connection = connection;
        Applications.ItemsSource = apps;
        Applications.SelectedItem = apps.FirstOrDefault(app => app.AppId == _preferences?.AppId) ?? apps.FirstOrDefault();
    }

    /// <summary>
    /// 切换应用时清除旧版本快照，并按新应用提供的渠道刷新发布目标。
    /// </summary>
    private void ApplicationChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        _session.ClearTarget();
        ReleaseSummary.Text = "尚未上传草稿。";
        if (SelectedApp is { } app)
        {
            Channels.ItemsSource = app.Channels.Select(channel => channel.Name);
            Channels.SelectedItem = app.Channels.Any(channel => channel.Name == _preferences?.Channel) ? _preferences!.Channel : app.Channels.FirstOrDefault()?.Name;
        }
        UpdateTarget();
        UpdateButtons();
    }

    /// <summary>
    /// 把已连接服务器、选中应用和渠道显示为本次发布目标。
    /// </summary>
    private void UpdateTarget()
    {
        TargetSummary.Text = _connection is { } connection && SelectedApp is { } app ? $"{connection.Address}\n{app.Name} · {app.AppId}\n渠道：{SelectedChannel}" : "连接服务器并选择应用。";
    }

    /// <summary>
    /// 选择项目、发布目录或现成归档，并使依赖旧输入的产物与草稿失效。
    /// </summary>
    private void ChooseInput(object sender, RoutedEventArgs e)
    {
        string path;
        if (InputKind.SelectedIndex == 1)
        {
            var dialog = new OpenFolderDialog { Title = "选择发布目录" };
            if (dialog.ShowDialog(this) != true) return;
            path = dialog.FolderName;
        }
        else
        {
            var dialog = new OpenFileDialog { Filter = InputKind.SelectedIndex == 0 ? "C# 项目|*.csproj" : "完整归档|*.zip;*.tar.gz", Title = "选择产物输入" };
            if (dialog.ShowDialog(this) != true) return;
            path = dialog.FileName;
        }
        // 重新选择同一路径时，磁盘内容也可能已经替换。
        if (InputPath.Text == path) InputChanged();
        else InputPath.Text = path;
        SavePreferences();
    }

    /// <summary>
    /// 输入或构建选项变化后，需要重新识别或生成产物。
    /// </summary>
    private void InputChanged()
    {
        _built = null;
        ArtifactSummary.Text = "选择输入后编译或识别产物。";
        ClearUpload();
    }

    /// <summary>
    /// 版本变化或重新构建时作废归档及发布快照。
    /// </summary>
    private void ClearUpload()
    {
        _session.ClearInput();
        ReleaseSummary.Text = "尚未上传草稿。";
        UpdateButtons();
    }

    /// <summary>
    /// 通过窗口统一的长操作入口执行构建或产物识别。
    /// </summary>
    private async void Build(object sender, RoutedEventArgs e) => await RunAsync(BuildAsync);

    /// <summary>
    /// 构建所选项目并展示实际发布身份，或检查所选目录及归档是否存在。
    /// </summary>
    private async Task BuildAsync(CancellationToken token)
    {
        InputChanged();
        if (InputKind.SelectedIndex == 0)
        {
            StageText.Text = "正在编译项目…";
            var built = await PublisherBuild.PublishAsync(InputPath.Text, PublishProfile.Text.Trim(), Configuration.Text.Trim(), Rid.Text.Trim(), Log, token);
            ReleaseVersion.Text = built.Version;
            Rid.Text = built.Rid;
            _built = built;
            ArtifactSummary.Text = $"本次输出：{_built.Directory}\n版本：{_built.Version} · RID：{_built.Rid} · 入口：{_built.Entry}";
            StageText.Text = "编译完成，可上传草稿。";
        }
        else
        {
            if (string.IsNullOrWhiteSpace(InputPath.Text)) throw new InvalidOperationException("请选择发布目录或归档。");
            if (InputKind.SelectedIndex == 1) PublisherBuild.ValidatePackagingTarget(Rid.Text.Trim());
            if (InputKind.SelectedIndex == 1 && !System.IO.Directory.Exists(InputPath.Text) ||
                InputKind.SelectedIndex == 2 && !File.Exists(InputPath.Text))
                throw new InvalidOperationException("所选产物不存在。");
            ArtifactSummary.Text = InputPath.Text + "\n填写产物的真实版本号与 RID 后上传。";
            StageText.Text = "产物已识别，可上传草稿。";
        }
        SavePreferences();
    }

    /// <summary>
    /// 上传本次归档，旧快照从开始上传时即失效。传输完成后等待服务确认字节身份。
    /// </summary>
    private async void Upload(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        _session.ClearTarget();
        var api = _connection?.Api ?? throw new InvalidOperationException("请先连接服务器。");
        var app = SelectedApp ?? throw new InvalidOperationException("请选择应用。");
        var version = ReleaseVersion.Text.Trim();
        var rid = Rid.Text.Trim();
        var input = InputPath.Text;
        if (InputKind.SelectedIndex == 0)
        {
            if (_built is null || rid != _built.Rid || version != _built.Version)
                throw new InvalidOperationException("版本号或平台与本次构建不一致，请检查配置并重新编译。");
            input = _built.Directory;
        }
        ReleaseSummary.Text = $"草稿 {version} · {app.AppId} · {rid}";
        StageText.Text = "正在准备并核对本地归档…";
        var reporting = true;
        var progress = new Progress<double>(value =>
        {
            if (!reporting) return;
            Progress.Value = value;
            StageText.Text = value >= 100 ? "归档已传输，服务正在校验与保存…" : $"正在上传 · {value:F0}%";
        });
        try
        {
            var release = await _session.UploadAsync(api, app.AppId, version, ReleaseNotes.Text, rid,
                input, InputKind.SelectedIndex == 2, Log, progress, token);
            ShowRelease(release);
        }
        finally { reporting = false; }
        SavePreferences();
    });

    /// <summary>
    /// 只读核对结果未知的上传或已发生冲突的版本，后续发布仍需用户确认。
    /// </summary>
    private async void Recheck(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        StageText.Text = "正在核对远端归档…";
        ShowRelease(await _session.RecheckAsync(token));
    });

    /// <summary>
    /// 展示已核对的远端版本，保留服务端已有的说明。
    /// </summary>
    private void ShowRelease(ReleaseView release)
    {
        ReleaseNotes.Text = release.Notes;
        ReleaseSummary.Text = $"{(release.Sealed ? "已封存版本" : "草稿")} {release.Version} · {release.Artifacts.Count}/{release.Rids.Count} 个归档";
        Status.Text = StageText.Text = _session.Confirmed is null
            ? "本平台归档已核对，请在其他平台上传完成后重新核对。"
            : "归档已核对，可确认发布。";
    }

    /// <summary>
    /// 展示本次上传确认的版本、渠道及各平台摘要，再提交同一份快照。
    /// </summary>
    private async void Publish(object sender, RoutedEventArgs e) => await RunAsync(token => SubmitAsync(false, token));

    /// <summary>
    /// 仅修改已发布渠道的强制标记。
    /// </summary>
    private async void ModifyForced(object sender, RoutedEventArgs e) => await RunAsync(token => SubmitAsync(true, token));

    /// <summary>
    /// 读取服务端的强制影响，提交发布或强制标记变更。
    /// </summary>
    private async Task SubmitAsync(bool changeForcedOnly, CancellationToken token)
    {
        var connection = _connection ?? throw new InvalidOperationException("请先连接。");
        var app = SelectedApp ?? throw new InvalidOperationException("请选择应用。");
        var upload = _session.Confirmed ?? throw new InvalidOperationException("请先上传并核对草稿。");
        var channel = SelectedChannel;
        var forced = ForcedUpdate.IsChecked == true;
        var impact = await connection.Api.GetPublicationImpactAsync(upload.AppId, upload.ReleaseId, token);
        var changes = impact.Where(item => item.Channel == channel).Select(item =>
            $"{item.Rid}：{item.CurrentMinimumVersion ?? "无强制要求"} → {(forced ? item.ForcedMinimumVersion : item.OptionalMinimumVersion) ?? "无强制要求"}");
        var digests = upload.ExpectedArtifacts.Select(a => $"{a.Key} · SHA-256\n{a.Value}");
        var text = $"服务器：{connection.Address}\n应用：{app.Name} ({upload.AppId})\n版本：{upload.Version}\n渠道：{channel}\n" +
            $"{(forced ? "强制更新" : "普通更新")}\n{string.Join("\n", changes)}\n影响以服务端提交结果为准。\n\n{string.Join("\n\n", digests)}";
        var action = changeForcedOnly ? "修改强制更新" : "确认发布";
        if (!ConfirmPublication(action, text)) return;
        var result = await _session.SubmitAsync(upload, channel, forced, changeForcedOnly, token);
        ReleaseSummary.Text = $"版本 {result.Version} · {channel} · {(forced ? "强制更新" : "普通更新")}";
        StageText.Text = Status.Text = changeForcedOnly ? "强制更新标记已修改。" : "发布完成，客户端可以检查更新。";
        Progress.Value = 100;
        SavePreferences();
    }

    /// <summary>
    /// 确认内容允许滚动和复制，多个平台的完整摘要可逐项核对。
    /// </summary>
    private bool ConfirmPublication(string action, string text)
    {
        var panel = new DockPanel { Margin = new Thickness(20) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Owner = this, Title = action, Content = panel, Width = 680, Height = 500,
            MinWidth = 420, MinHeight = 280, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var accept = new Button { Content = action, Style = (Style)FindResource("PrimaryButton") };
        accept.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 10, 0) });
        buttons.Children.Add(accept);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(new TextBox
        {
            Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 0, 0, 16)
        });
        return dialog.ShowDialog() == true;
    }

    /// <summary>
    /// 请求取消当前操作；界面等待操作完成清理后才恢复可编辑状态。
    /// </summary>
    private void Cancel(object sender, RoutedEventArgs e) => _operation?.Cancel();

    /// <summary>
    /// 在系统浏览器打开当前服务器的应用或版本管理页面。
    /// </summary>
    private void OpenConsole(object sender, RoutedEventArgs e)
    {
        try
        {
            var root = _connection?.Address ?? new Uri(ServerAddress.Text.TrimEnd('/') + "/");
            var path = SelectedApp is { } app ? "apps/" + Uri.EscapeDataString(app.AppId) +
                (_session.ReleaseId is { } id ? "/releases/" + id : "") : "";
            Process.Start(new ProcessStartInfo(new Uri(root, path).AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) { Status.Text = "无法打开管理台：" + error.Message; }
    }

    /// <summary>
    /// 统一管理窗口忙碌、取消和错误展示；一次只运行一个会改变发布上下文的操作。
    /// </summary>
    private async Task RunAsync(Func<CancellationToken, Task> operation)
    {
        if (_operation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation; UpdateButtons(); Progress.Value = 0;
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException)
        {
            Status.Text = "已取消。请重新读取草稿状态后继续。";
            StageText.Text = "操作已取消";
            ShowPendingUpload();
        }
        catch (Exception error)
        {
            var detail = error is ApiException api ? ServerError(api) : error.Message;
            if (error is ApiException { StatusCode: 409 }) detail += " 请重新核对版本和归档后再确认。";
            Status.Text = detail; StageText.Text = "操作未完成"; Log(detail);
            ShowPendingUpload();
        }
        finally { _operation = null; UpdateButtons(); }

        void ShowPendingUpload()
        {
            if (_session.ReleaseId is not null && _session.Confirmed is null)
                ReleaseSummary.Text = $"版本 {ReleaseVersion.Text.Trim()} · 请重新核对归档或再次上传。";
        }
    }

    /// <summary>
    /// 优先展示生成客户端已读取的问题详情，缺少详情时再解析原始响应。
    /// </summary>
    private static string ServerError(ApiException error)
    {
        var detail = (error as ApiException<ApiProblem>)?.Result?.Detail;
        if (!string.IsNullOrWhiteSpace(detail)) return detail;
        try { using var value = JsonDocument.Parse(error.Response ?? ""); return value.RootElement.GetProperty("detail").GetString() ?? "服务请求未完成。"; }
        catch (JsonException) { return "服务响应不完整，请检查连接后重试。"; }
        catch (KeyNotFoundException) { return "服务请求未完成，请重新连接。"; }
    }

    /// <summary>
    /// 调度到 WPF 线程追加构建输出，并滚动到最新日志。
    /// </summary>
    private void Log(string line) => Dispatcher.InvokeAsync(() =>
    {
        BuildLog.AppendText(line + Environment.NewLine);
        if (BuildLog.Text.Length > 200_000) BuildLog.Text = BuildLog.Text[^150_000..];
        BuildLog.ScrollToEnd();
    });

    /// <summary>
    /// 根据连接和忙碌状态更新按钮及输入可用性，防止执行中更换发布上下文。
    /// </summary>
    private void UpdateButtons()
    {
        var idle = _operation is null;
        ConnectButton.IsEnabled = idle; BuildButton.IsEnabled = idle; UploadButton.IsEnabled = idle && _connection is not null && SelectedApp is not null;
        PublishButton.IsEnabled = idle && _connection is not null && _session.Confirmed is not null;
        RecheckButton.IsEnabled = idle && _connection is not null && _session.ReleaseId is not null;
        ModifyForcedButton.IsEnabled = idle && _connection is not null && _session.Confirmed?.ActiveChannels.Contains(SelectedChannel) == true;
        CancelButton.IsEnabled = !idle;
        ForcedUpdate.IsEnabled = idle;
        Applications.IsEnabled = idle; Channels.IsEnabled = idle; InputKind.IsEnabled = idle;
        ServerAddress.IsEnabled = idle; PublishToken.IsEnabled = idle; InputPath.IsEnabled = idle;
        ChooseInputButton.IsEnabled = idle;
        PublishProfile.IsEnabled = idle; Rid.IsEnabled = idle; Configuration.IsEnabled = idle;
        ReleaseVersion.IsEnabled = idle; ReleaseNotes.IsEnabled = idle;
    }

    /// <summary>
    /// 在本机保存非敏感选择。写入失败时保留已完成的操作结果，另行提示配置未保存。
    /// </summary>
    private void SavePreferences()
    {
        // 偏好文件不保存发布令牌；令牌只由 CredentialStore 按服务器地址保存到 Windows 凭据管理器。
        _preferences = new Preferences(ServerAddress.Text.Trim(), SelectedApp?.AppId, SelectedChannel, InputPath.Text,
            InputKind.SelectedIndex, PublishProfile.Text, Configuration.Text, Rid.Text);
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_preferences));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text += " 本机配置未保存，请检查目录权限、文件占用和磁盘空间。";
            Log(error.Message);
        }
    }
}
