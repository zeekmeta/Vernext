namespace Vernext.PackageProbe;

/// <summary>
/// 仅引用 NuGet 的 AOT 消费者。验收从最终程序中核对声明原文。
/// </summary>
internal static class UnusedLicenseProbe
{
    /// <summary>
    /// 整个程序不调用 Vernext，也不通过反射或初始化代码保留资源。
    /// </summary>
    private static void Main() => Console.WriteLine("Application ready.");
}
