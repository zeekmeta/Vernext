namespace Vernext.Internal;

/// <summary>
/// 统一校验并规范化候选与验证结果中的 SHA-256 文本。
/// </summary>
internal static class Sha256Value
{
    /// <summary>
    /// 去除首尾空白，验证 64 个十六进制字符并转换为大写。
    /// </summary>
    /// <param name="value">调用方提供的 SHA-256 文本。</param>
    /// <returns>规范化的 64 字符大写十六进制摘要。</returns>
    /// <exception cref="ArgumentException">值为空、长度错误或包含非十六进制字符。</exception>
    public static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A SHA-256 value is required.", nameof(value));
        }

        value = value.Trim();
        if (value.Length != 64)
        {
            throw new ArgumentException("The SHA-256 value must contain 64 hexadecimal characters.", nameof(value));
        }

        try
        {
            return Convert.ToHexString(Convert.FromHexString(value));
        }
        catch (FormatException exception)
        {
            throw new ArgumentException("The SHA-256 value must contain 64 hexadecimal characters.", nameof(value), exception);
        }
    }
}
