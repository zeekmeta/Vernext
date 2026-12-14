using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Vernext.AvaloniaSample;

/// <summary>
/// Avalonia 更新示例的应用入口，统一管理主窗口、显式退出和资源释放。
/// </summary>
internal sealed class App : Application
{
    /// <inheritdoc />
    /// <remarks>为示例窗口加载 Fluent 样式并固定浅色主题。</remarks>
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
    }

    /// <inheritdoc />
    /// <remarks>使用显式关闭模式，让系统退出、窗口退出与托盘退出共用业务确认流程。</remarks>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var window = new MainWindow(desktop, desktop.Args ?? []);
            desktop.MainWindow = window;
            // 系统退出与托盘退出复用本应用的收尾，不能在退出通知里提交更新。
            desktop.ShutdownRequested += (_, e) =>
            {
                if (window.ShutdownApproved) return;
                e.Cancel = true;
                _ = window.RequestExitAsync();
            };
            desktop.Exit += (_, _) => window.ReleaseResources();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
