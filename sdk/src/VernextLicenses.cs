namespace Vernext;

/// <summary>
/// 提供当前 Vernext 及其随包交付的 helper 的离线许可声明。
/// </summary>
public static class VernextLicenses
{
    /// <summary>
    /// 读取组包时汇总的版权、许可和第三方声明，可直接用于显示或复制。
    /// </summary>
    public static string GetText()
    {
        using var stream = typeof(VernextLicenses).Assembly.GetManifestResourceStream("Vernext.Licenses")
            ?? throw new InvalidDataException("The embedded Vernext licenses are missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
