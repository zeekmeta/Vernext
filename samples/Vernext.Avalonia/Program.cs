using Avalonia;

namespace Vernext.AvaloniaSample;

/// <summary>
/// 启动 Avalonia 示例，或按命令行参数输出当前应用版本。
/// </summary>
internal static class Program
{
    /// <summary>
    /// 处理版本查询参数，否则启动平台对应的 Avalonia 桌面生命周期。
    /// </summary>
    /// <param name="args">命令行参数；仅传入 --version 时不创建窗口。</param>
    /// <returns>版本查询成功返回零，否则返回桌面应用的退出码。</returns>
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine(MainWindow.CurrentVersion);
            return 0;
        }
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args);
    }
}
